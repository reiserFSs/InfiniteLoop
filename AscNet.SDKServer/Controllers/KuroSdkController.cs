using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AscNet.Common.Database;
using AscNet.Common.Util;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AscNet.SDKServer.Controllers
{
    internal class KuroSdkController : IRegisterable
    {
        private const string LocalCuid = "1";
        private const string LocalEmail = "test@ascnet.local";
        private const string LocalUsername = "test";
        private const string LocalToken = "ascnet-local-token";
        private const string LocalOauthCode = "ascnet-local-oauth-code";
        private const string LocalAccessToken = "ascnet-local-access-token";
        private const int SteamLoginType = 23;

        private const int MaxSdkFormBodyBytes = 16 * 1024;

        public static void Register(WebApplication app)
        {
            // Bound raw form body bytes (including chunked URL-encoded requests) before ReadFormAsync.
            app.Use(async (ctx, next) =>
            {
                if (ctx.Request.Path.StartsWithSegments("/sdkcom") && ctx.Request.HasFormContentType)
                {
                    if (ctx.Request.ContentLength is > MaxSdkFormBodyBytes)
                    {
                        await Results.Json(new { code = -1, msg = "Payload too large", data = new { } }).ExecuteAsync(ctx);
                        return;
                    }
                    try
                    {
                        using MemoryStream bounded = new();
                        byte[] chunk = new byte[4096];
                        int total = 0;
                        while (true)
                        {
                            int read = await ctx.Request.Body.ReadAsync(chunk, ctx.RequestAborted);
                            if (read == 0)
                                break;
                            total += read;
                            if (total > MaxSdkFormBodyBytes)
                            {
                                await Results.Json(new { code = -1, msg = "Payload too large", data = new { } }).ExecuteAsync(ctx);
                                return;
                            }
                            bounded.Write(chunk, 0, read);
                        }
                        bounded.Position = 0;
                        ctx.Request.Body = bounded;
                        await ctx.Request.ReadFormAsync(
                            new Microsoft.AspNetCore.Http.Features.FormOptions
                            {
                                ValueLengthLimit = MaxSdkFormBodyBytes,
                                MultipartBodyLengthLimit = MaxSdkFormBodyBytes,
                                KeyLengthLimit = 256,
                                ValueCountLimit = 64
                            },
                            ctx.RequestAborted);
                    }
                    catch (InvalidDataException)
                    {
                        await Results.Json(new { code = -1, msg = "Payload too large", data = new { } }).ExecuteAsync(ctx);
                        return;
                    }
                }
                await next(ctx);
            });
            app.MapMethods("/sdkcom/v2/login/accLogin.lg", ["GET", "POST"], HandleAccountLogin);
            app.MapMethods("/sdkcom/v2/login/phoneToken.lg", ["GET", "POST"], HandleAccountLogin);
            app.MapMethods("/sdkcom/v2/login/emailPwd.lg", ["GET", "POST"], HandleEmailLogin);
            app.MapMethods("/sdkcom/v2/login/third/steam.lg", ["GET", "POST"], HandleLogin);
            app.MapMethods("/sdkcom/v2/login/third/pc/mark.lg", ["GET", "POST"], HandleThirdLoginMark);
            app.MapMethods("/sdkcom/v2/login/third/pc/browser.lg", ["GET", "POST"], HandleThirdLoginBrowser);
            app.MapMethods("/sdkcom/v2/login/auto.lg", ["GET", "POST"], HandleAutoLogin);
            app.MapMethods("/sdkcom/v2/login/real-name/login.lg", ["GET", "POST"], HandleLogin);
            app.MapMethods("/sdkcom/v2/login/preambleCode.lg", ["GET", "POST"], HandleLogin);
            app.MapMethods("/sdkcom/v2/auth/getToken.lg", ["GET", "POST"], HandleAccessToken);
            app.MapMethods("/sdkcom/v2/user/oauth/code/generate.lg", ["GET", "POST"], HandleOauthCode);
            app.MapMethods("/sdkcom/v2/sys/europe/config.lg", ["GET", "POST"], HandleSystemConfig);
            app.MapGet("/sdkcom/v2/android/sys/europe/config.lg", HandleAndroidEuropeConfig);
            app.MapMethods("/sdkcom/v2/sys/conf.lg", ["GET", "POST"], HandleSystemConfig);
            app.MapGet("/sdkcom/v2/sys/player-config.json", HandlePlayerConfig);
            app.MapMethods("/sdkcom/v2/user/game/role.lg", ["GET", "POST"], HandleOk);
            app.MapMethods("/sdkcom/v2/heartbeat/tokenCheck.lg", ["GET", "POST"], HandleTokenCheck);
            app.MapMethods("/sdkcom/v2/heartbeat/switchStatus.lg", ["GET", "POST"], HandleOk);
            app.MapMethods("/sdkcom/v2/bind/device/status.lg", ["GET", "POST"], HandleOk);
            app.MapMethods("/sdkcom/v2/bind/device.lg", ["GET", "POST"], HandleOk);
            app.MapMethods("/sdkcom/v2/real-name-info/check.lg", ["GET", "POST"], HandleRealNameCheck);
            app.MapGet("/sdkcom/v2/local/login", HandleLocalLoginPage);
            app.MapMethods("/sdkcom/v2/local/{**path}", ["GET", "POST"], HandleOk);
        }

        private enum SdkTenant
        {
            Cn,
            GlobalLocal
        }

        private enum AndroidGrantKind { Code, Access, Auto }
        private sealed record AndroidSelection(Account Account, string Revision);
        private sealed record AndroidGrant(long Uid, string AccountToken, string Revision, string Region, AndroidGrantKind Kind, long ExpiresAt);
        private static readonly object AndroidGrantLock = new();
        private static readonly Dictionary<string, AndroidGrant> AndroidGrants = new(StringComparer.Ordinal);
        private const int AndroidGrantLimit = 4096;
        private const int AndroidCodeSeconds = 120;
        private const int AndroidTokenSeconds = 3600;
        private static Func<long> AndroidGrantClock = static () => Environment.TickCount64;

        private static string? DecodeAndroidPassword(string? encoded)
        {
            if (string.IsNullOrEmpty(encoded) || encoded.Length > 2048 || encoded.Length % 4 != 0) return null;
            char[] chars = encoded.ToCharArray();
            for (int i = 0; i < chars.Length; i += 4)
            {
                (chars[i], chars[i + 2]) = (chars[i + 2], chars[i]);
                (chars[i + 1], chars[i + 3]) = (chars[i + 3], chars[i + 1]);
            }
            string base64 = new(chars);
            try
            {
                byte[] bytes = Convert.FromBase64String(base64);
                if (bytes.Length == 0 || Convert.ToBase64String(bytes) != base64) return null;
                return new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (Exception error) when (error is FormatException or DecoderFallbackException) { return null; }
        }

        private static void PruneAndroidGrants(long now)
        {
            foreach (string key in AndroidGrants.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
                AndroidGrants.Remove(key);
        }

        private static AndroidSelection? CurrentAndroidSelection()
        {
            IMongoCollection<BsonDocument> collection = AscNet.Common.Common.db.GetCollection<BsonDocument>("android_settings");
            BsonDocument identity = new("_id", "selected_account");
            BsonDocument? setting = collection.Find(identity).FirstOrDefault();
            if (setting is null || !setting.TryGetValue("uid", out BsonValue uid) || !(uid.IsInt64 || uid.IsInt32)) return null;
            if (!setting.Contains("revision"))
            {
                BsonDocument filter = new() { ["_id"] = "selected_account", ["uid"] = uid, ["revision"] = new BsonDocument("$exists", false) };
                BsonDocument update = new("$set", new BsonDocument("revision", Guid.NewGuid().ToString("D")));
                setting = collection.FindOneAndUpdate(filter, update, new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After })
                    ?? collection.Find(identity).FirstOrDefault();
            }
            if (setting is null || !setting.TryGetValue("uid", out uid) || !(uid.IsInt64 || uid.IsInt32)
                || !setting.TryGetValue("revision", out BsonValue revision) || !revision.IsString
                || !Guid.TryParseExact(revision.AsString, "D", out _)) return null;
            Account? account = Account.FromUID(uid.ToInt64());
            return account is null ? null : new AndroidSelection(account, revision.AsString);
        }

        private static string AddAndroidGrant(AndroidSelection selection, string region, AndroidGrantKind kind, long expiresAt)
        {
            string token;
            do token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            while (AndroidGrants.ContainsKey(token));
            AndroidGrants.Add(token, new AndroidGrant(selection.Account.Uid, selection.Account.Token, selection.Revision, region, kind, expiresAt));
            return token;
        }

        private static bool MatchesAndroidGrant(AndroidSelection selection, string region, AndroidGrant grant, AndroidGrantKind kind, long now) =>
            grant.Kind == kind && grant.ExpiresAt > now && grant.Uid == selection.Account.Uid
            && grant.Revision == selection.Revision && grant.Region == region
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(grant.AccountToken), Encoding.UTF8.GetBytes(selection.Account.Token));

        private static IResult AndroidLoginResponse(HttpContext ctx, AndroidSelection selection)
        {
            long now = AndroidGrantClock();
            Account account = selection.Account;
            string? region = ClientRegions.AndroidRegionFromPackage(RequestValue(ctx, "pkg"));
            if (region is null) return InvalidCredentials();
            string code, autoToken;
            lock (AndroidGrantLock)
            {
                PruneAndroidGrants(now);
                if (AndroidGrants.Count > AndroidGrantLimit - 2) return InvalidCredentials();
                code = AddAndroidGrant(selection, region, AndroidGrantKind.Code, now + AndroidCodeSeconds * 1000L);
                autoToken = AddAndroidGrant(selection, region, AndroidGrantKind.Auto, now + AndroidTokenSeconds * 1000L);
            }
            bool cn = ResolveTenant(ctx) == SdkTenant.Cn;
            Dictionary<string, object> data = new()
            {
                ["id"] = account.Uid, ["cuid"] = account.Uid.ToString(CultureInfo.InvariantCulture),
                ["username"] = account.Username, ["loginType"] = cn ? 0 : 13,
                ["code"] = code, ["autoToken"] = autoToken, ["firstLgn"] = 0,
                ["sdkuserid"] = account.Uid.ToString(CultureInfo.InvariantCulture), ["bindDevSwitch"] = false,
                ["showPaw"] = cn ? 0 : false
            };
            if (cn) { data["age"] = CnSdkCompatibilityAge; data["phoneCheck"] = 0; data["idStat"] = 0; }
            return Results.Json(new { code = 0, msg = "success", timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), data });
        }

        private static IResult HandleAndroidPasswordLogin(HttpContext ctx)
        {
            if (!AndroidRequestWithinLimit(ctx) || !AccountController.TryAndroidSdkLogin(ctx)) return InvalidCredentials();
            string? username = RequestValue(ctx, ResolveTenant(ctx) == SdkTenant.Cn ? "loginName" : "email");
            string? password = DecodeAndroidPassword(RequestValue(ctx, "password"));
            if (string.IsNullOrEmpty(username) || username.Length > 256 || password is null) return InvalidCredentials();
            AndroidSelection? selected = CurrentAndroidSelection();
            if (selected is null || selected.Account.Uid is <= 0 or > int.MaxValue || selected.Account.Username != username) return InvalidCredentials();
            Account? verified = Account.FromUsername(username, password);
            AndroidSelection? current = CurrentAndroidSelection();
            return verified is null || current is null || verified.Uid != selected.Account.Uid
                || current.Account.Uid != selected.Account.Uid || current.Revision != selected.Revision
                ? InvalidCredentials() : AndroidLoginResponse(ctx, new AndroidSelection(verified, selected.Revision));
        }

        private static IResult HandleAndroidAutoLogin(HttpContext ctx)
        {
            if (!AndroidRequestWithinLimit(ctx) || !AccountController.TryAndroidSdkLogin(ctx)) return InvalidCredentials();
            string? region = ClientRegions.AndroidRegionFromPackage(RequestValue(ctx, "pkg"));
            string? token = region == "cn" ? RequestValue(ctx, "autoToken", "token") : RequestValue(ctx, "token", "autoToken");
            if (region is null || token is null || token.Length != 64) return InvalidCredentials();
            AndroidSelection? selected = CurrentAndroidSelection();
            if (selected is null) return InvalidCredentials();
            long now = AndroidGrantClock();
            lock (AndroidGrantLock)
            {
                PruneAndroidGrants(now);
                if (!AndroidGrants.TryGetValue(token, out AndroidGrant? grant) || !MatchesAndroidGrant(selected, region, grant, AndroidGrantKind.Auto, now))
                    return InvalidCredentials();
                AndroidGrants.Remove(token);
            }
            return AndroidLoginResponse(ctx, selected);
        }

        private static IResult HandleAndroidAccessToken(HttpContext ctx)
        {
            if (!AndroidRequestWithinLimit(ctx) || !AccountController.TryAndroidSdkLogin(ctx)) return InvalidCredentials();
            string? code = RequestValue(ctx, "code");
            string? region = ClientRegions.AndroidRegionFromPackage(RequestValue(ctx, "pkg"));
            if (region is null || code is null || code.Length != 64) return InvalidCredentials();
            AndroidSelection? selected = CurrentAndroidSelection();
            if (selected is null) return InvalidCredentials();
            long now = AndroidGrantClock();
            string access;
            lock (AndroidGrantLock)
            {
                PruneAndroidGrants(now);
                if (!AndroidGrants.TryGetValue(code, out AndroidGrant? grant) || !MatchesAndroidGrant(selected, region, grant, AndroidGrantKind.Code, now))
                    return InvalidCredentials();
                AndroidGrants.Remove(code);
                access = AddAndroidGrant(selected, region, AndroidGrantKind.Access, now + AndroidTokenSeconds * 1000L);
            }
            return Results.Json(new { code = 0, msg = "success", data = new { access_token = access, expires_in = AndroidTokenSeconds } });
        }

        internal static bool IsAndroidSdkAccessTokenValid(Account account, string? token, string region)
        {
            if (token is null || token.Length != 64) return false;
            AndroidSelection? selected = CurrentAndroidSelection();
            if (selected is null || selected.Account.Uid != account.Uid) return false;
            long now = AndroidGrantClock();
            lock (AndroidGrantLock)
            {
                PruneAndroidGrants(now);
                return AndroidGrants.TryGetValue(token, out AndroidGrant? grant) && MatchesAndroidGrant(selected, region, grant, AndroidGrantKind.Access, now);
            }
        }

        private static bool IsAndroidLocalSdk(HttpContext ctx)
        {
            string? region = ClientRegions.AndroidRegionFromPackage(RequestValue(ctx, "pkg"));
            return Environment.GetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE") == "1"
                && ctx.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote)
                && ((region is "en" or "jp" or "tw" or "kr" && string.Equals(RequestValue(ctx, "os"), "Android", StringComparison.OrdinalIgnoreCase))
                    || (region == "cn" && string.Equals(RequestValue(ctx, "os"), "AND", StringComparison.OrdinalIgnoreCase)));
        }

        private static bool AndroidRequestWithinLimit(HttpContext ctx)
        {
            const int maxBytes = 16 * 1024;
            if (ctx.Request.ContentLength is > maxBytes || Encoding.UTF8.GetByteCount(ctx.Request.QueryString.Value ?? "") > maxBytes) return false;
            if (!ctx.Request.HasFormContentType) return true;
            long count = 0;
            foreach (var field in ctx.Request.Form)
            {
                count += Encoding.UTF8.GetByteCount(field.Key);
                foreach (string? value in field.Value) count += Encoding.UTF8.GetByteCount(value ?? "");
                if (count > maxBytes) return false;
            }
            return true;
        }

        private static IResult HandleAndroidEuropeConfig(HttpContext ctx) =>
            Environment.GetEnvironmentVariable("ASCNET_ANDROID_LOCAL_MODE") == "1"
            && ctx.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote)
                ? Results.Json(new { code = 0, msg = "success", data = true }) : Results.NotFound();

        private abstract record ParsedCnAutoToken
        {
            private ParsedCnAutoToken() { }

            public sealed record Raw(string Token) : ParsedCnAutoToken;
            public sealed record Wrapped(string Token, long Expiry) : ParsedCnAutoToken;
            public sealed record Invalid : ParsedCnAutoToken;
        }

        private static IResult HandleEmailLogin(HttpContext ctx) => IsAndroidLocalSdk(ctx)
            ? (ResolveTenant(ctx) == SdkTenant.Cn ? InvalidCredentials() : HandleAndroidPasswordLogin(ctx))
            : HandleLogin(ctx);

        private static IResult HandleLogin(HttpContext ctx) => IsAndroidLocalSdk(ctx) ? InvalidCredentials() : ResolveTenant(ctx) switch
        {
            SdkTenant.Cn => InvalidCredentials(),
            SdkTenant.GlobalLocal => Results.Json(new
            {
                code = 0,
                msg = "success",
                data = LoginData(ctx)
            }),
            _ => throw new UnreachableException()
        };

        private static IResult HandleAccessToken(HttpContext ctx)
        {
            if (IsAndroidLocalSdk(ctx))
            {
                if (!AndroidRequestWithinLimit(ctx) || !AccountController.TryAndroidSdkLogin(ctx))
                    return InvalidCredentials();
                return ResolveTenant(ctx) == SdkTenant.Cn && Account.FromToken(RequestValue(ctx, "code") ?? "") is not null
                    ? HandleCnAccessToken(ctx)
                    : HandleAndroidAccessToken(ctx);
            }
            return ResolveTenant(ctx) switch
            {
                SdkTenant.Cn => HandleCnAccessToken(ctx),
                SdkTenant.GlobalLocal => Results.Json(new
                {
                    code = 0,
                    msg = "success",
                    access_token = LocalAccessToken,
                    expires_in = 2592000,
                    data = new
                    {
                        access_token = LocalAccessToken,
                        expires_in = 2592000
                    }
                }),
                _ => throw new UnreachableException()
            };
        }

        private static IResult HandleCnAccessToken(HttpContext ctx)
        {
            if (!AccountController.TryCheckSharedAuthRateLimit(ctx))
                return Results.Json(new { code = -1, msg = "Too many requests", data = new { } }, statusCode: StatusCodes.Status429TooManyRequests);
            string? code = RequestValue(ctx, "code");
            if (string.IsNullOrEmpty(code) || code.Length > 256)
                return InvalidCredentials();
            Account? account = Account.FromToken(code);
            if (account is null)
                return InvalidCredentials();
            // AscNet policy: local OAuth codes use the persisted, randomly generated account token.
            return Results.Json(new
            {
                code = 0,
                msg = "success",
                access_token = account.Token,
                expires_in = LocalSdkExpiryHintSeconds,
                data = new { access_token = account.Token, expires_in = LocalSdkExpiryHintSeconds }
            });
        }

        private static IResult HandleOauthCode(HttpContext ctx) => IsAndroidLocalSdk(ctx) ? InvalidCredentials() : ResolveTenant(ctx) switch
        {
            SdkTenant.Cn => HandleCnOauthCode(ctx),
            SdkTenant.GlobalLocal => Results.Json(new
            {
                code = 0,
                msg = "success",
                data = new
                {
                    oauthCode = LocalOauthCode,
                    code = LocalOauthCode
                }
            }),
            _ => throw new UnreachableException()
        };

        private static IResult HandleCnOauthCode(HttpContext ctx)
        {
            string? token = RequestValue(ctx, "access_token", "accessToken");
            Account? account = string.IsNullOrEmpty(token) ? null : Account.FromToken(token);
            if (account is null)
                return InvalidCredentials();
            return Results.Json(new { code = 0, msg = "success", data = new { oauthCode = account.Token, code = account.Token } });
        }

        private static IResult HandleThirdLoginMark(HttpContext ctx)
        {
            string mark = RequestValue(ctx, "mark") ?? "ascnet-local-third-login";
            return Results.Json(new
            {
                code = 0,
                msg = "success",
                data = new
                {
                    ready = 1,
                    mark
                }
            });
        }

        private static IResult HandleThirdLoginBrowser(HttpContext ctx)
        {
            string origin = LocalSdkOrigin(ctx);
            string mark = RequestValue(ctx, "mark") ?? "ascnet-local-third-login";
            string type = RequestValue(ctx, "type", "loginType") ?? SteamLoginType.ToString();
            string url = $"{origin}/sdkcom/v2/local/login?mark={Uri.EscapeDataString(mark)}&type={Uri.EscapeDataString(type)}";
            return Results.Json(new
            {
                code = 0,
                msg = "success",
                data = url,
                url
            });
        }

        private static IResult HandleSystemConfig(HttpContext ctx)
        {
            if (IsAndroidLocalSdk(ctx))
            {
                if (!AndroidRequestWithinLimit(ctx)) return InvalidCredentials();
                Dictionary<string, object> data = PlayerConfigData(ctx);
                data["clientSwitch"] = new { krData = false, webAccelerated = false, gamestats = false };
                data["clientUrl"] = JsonConvert.DeserializeObject<Dictionary<string, object>>((string)data["clientUrl"])!;
                if (ClientRegions.AndroidRegionFromPackage(RequestValue(ctx, "pkg")) == "cn")
                {
                    data["thirdLogin"] = new { tourist = new { enabled = 0 }, accLogin = new { enabled = 1 },
                        accReg = new { enabled = 0 }, phone = new { enabled = 0 }, phoneQk = new { enabled = 0 },
                        qq = new { enabled = 0 }, wechat = new { enabled = 0 }, taptap = new { enabled = 0 }, qrLogin = new { enabled = 0 } };
                    data["pwdLife"] = string.Empty;
                }
                else data["thirdLogin"] = new { tourist = new { enabled = 0 }, emailLogin = new { enabled = 1 }, emailReg = new { enabled = 0 } };
                return Results.Json(new { code = 0, msg = "success", timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), data });
            }
            return Results.Json(new
            {
                code = 0,
                msg = "success",
                data = PlayerConfigData(ctx)
            });
        }

        private static IResult HandlePlayerConfig(HttpContext ctx)
        {
            return Results.Json(PlayerConfigData(ctx));
        }

        private static IResult HandleLocalLoginPage(HttpContext ctx)
        {
            string origin = LocalSdkOrigin(ctx);
            string gateUrl = $"{origin}/api/Login/Login";
            string html = $$"""
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>AscNet Local Login</title>
  <style>
    :root { color-scheme: dark; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif; background: #0f1117; color: #f6f7fb; }
    body { margin: 0; min-height: 100vh; display: grid; place-items: center; }
    main { width: min(520px, calc(100vw - 48px)); padding: 32px; border: 1px solid #2d3342; border-radius: 18px; background: #171b25; box-shadow: 0 18px 48px rgba(0,0,0,.35); }
    h1 { margin: 0 0 12px; font-size: 26px; }
    p { line-height: 1.55; color: #cbd2e1; }
    code { color: #9ae6b4; word-break: break-all; }
    .ok { margin-top: 18px; padding: 14px 16px; border-radius: 12px; background: #10291d; color: #a7f3d0; }
  </style>
</head>
<body>
  <main>
    <h1>AscNet local login is active</h1>
    <p>The Steam KRSDK bridge is routed to this AscNet instance.</p>
    <p>Create or select the local AscNet account with <code>run_steam.py --ascnet-username</code>; the bridge maps successful Steam/KRSDK login callbacks to that account at <code>{{WebUtility.HtmlEncode(gateUrl)}}</code>.</p>
    <div class="ok">Close this window and press login again after the Steam/KRSDK account has authenticated.</div>
  </main>
</body>
</html>
""";
            return Results.Content(html, "text/html");
        }

        private static Dictionary<string, object> PlayerConfigData(HttpContext ctx)
        {
            SdkTenant tenant = ResolveTenant(ctx);
            string origin = LocalSdkOrigin(ctx);
            string playerConfigUrl = $"{origin}/sdkcom/v2/sys/player-config.json" + (tenant == SdkTenant.Cn ? "?region=cn" : "");
            string pcGeetestUrl = $"{origin}/sdkcom/v2/local/geetest";
            string accCenterUrl = $"{origin}/sdkcom/v2/local/account-center";
            string pcThirdLoginUrl = $"{origin}/sdkcom/v2/local/login";
            string customerServiceUrl = $"{origin}/sdkcom/v2/local/customer-service";
            string sobotRedDotUrl = $"{origin}/sdkcom/v2/local/sobot/red-dot";
            string googlePcAuthResultUrl = $"{origin}/sdkcom/v2/local/google-pc-auth-result";
            string emailSystemUrl = $"{origin}/sdkcom/v2/local/email-system";
            string bizsirenUrl = $"{origin}/sdkcom/v2/local/bizsiren";
            string clientUrl = JsonConvert.SerializeObject(new Dictionary<string, object>
            {
                ["pcGeetestUrl"] = pcGeetestUrl,
                ["accCenterUrl"] = accCenterUrl,
                ["pcThirdLoginUrl"] = pcThirdLoginUrl,
                ["kefu"] = customerServiceUrl,
                ["kefuServ"] = customerServiceUrl,
                ["sobot"] = 1,
                ["sobotRedDotUrl"] = sobotRedDotUrl,
                ["googlePcAuthResultUrl"] = googlePcAuthResultUrl,
                ["emailSystemUrl"] = emailSystemUrl,
                ["bizsiren"] = bizsirenUrl
            });

            return new Dictionary<string, object>
            {
                ["link"] = new[] { new { url = playerConfigUrl, weight = 1 } },
                ["clientSwitch"] = 1,
                ["ageCheckBox"] = 0,
                ["regionMinAge"] = 0,
                ["googlePcConsumeIntervalSec"] = 60,
                ["audioSwitch"] = 1,
                ["kefuSessionExpireHour"] = 1,
                ["ignoreCheckWndVisibleForWin"] = 0,
                ["enableTransparentJiYanWebviewForWin"] = 0,
                ["clientFocus"] = 1,
                ["krData"] = 0,
                ["marketAppsFlyer"] = 0,
                ["pcGeetestUrl"] = pcGeetestUrl,
                ["accCenterUrl"] = accCenterUrl,
                ["clientUrl"] = clientUrl,
                ["pcThirdLoginUrl"] = pcThirdLoginUrl,
                ["thirdLogin"] = tenant switch
                {
                    SdkTenant.Cn => CnThirdLoginPolicy(),
                    SdkTenant.GlobalLocal => 1,
                    _ => throw new UnreachableException()
                },
                ["heartFreq"] = 60,
                ["kefuInterval"] = 60,
                ["kefu"] = customerServiceUrl,
                ["kefuServ"] = customerServiceUrl,
                ["sobot"] = 1,
                ["sobotRedDotUrl"] = sobotRedDotUrl,
                ["googlePcAuthResultUrl"] = googlePcAuthResultUrl,
                ["emailSystemUrl"] = emailSystemUrl,
                ["bizsiren"] = bizsirenUrl,
                ["webviewIgnoreCertErrorForWin"] = 1,
                ["disableAgreementRemainDlgForWin"] = 1,
                ["PayEventFixedForPCSteam"] = 1,
                ["clientFocusForSteamDeck"] = 1,
                ["useGoogleSDKForWin"] = 1,
                ["disableWebviewVideoSupportedForWin"] = 0,
                ["useNewClientFocus"] = 0,
                ["enableTransparentJiYanWebview"] = 0
            };
        }

        private static string LocalSdkOrigin(HttpContext ctx)
        {
            string? configuredOrigin = Environment.GetEnvironmentVariable("ASCNET_PUBLIC_HTTP_ORIGIN")?.TrimEnd('/');
            if (!string.IsNullOrEmpty(configuredOrigin))
                return configuredOrigin;

            string scheme = ctx.Request.Headers["X-Forwarded-Proto"].FirstOrDefault() ?? ctx.Request.Scheme;
            string host = ctx.Request.Headers["X-Forwarded-Host"].FirstOrDefault() ?? ctx.Request.Host.Value;
            return $"{scheme}://{host}".TrimEnd('/');
        }


        private static IResult HandleRealNameCheck(HttpContext ctx)
        {
            return Results.Json(new
            {
                code = 0,
                msg = "success",
                data = new
                {
                    realNameMethod = 0,
                    realNameKey = string.Empty,
                    realNameUrl = string.Empty
                }
            });
        }

        private static IResult HandleOk(HttpContext ctx)
        {
            return Results.Json(new
            {
                code = 0,
                msg = "success",
                data = new { }
            });
        }

        private static IResult HandleTokenCheck(HttpContext ctx)
        {
            return HandleOk(ctx);
        }

        private static object LoginData(HttpContext ctx)
        {
            string cuid = RequestValue(ctx, "cuid", "uid", "userId", "id") ?? LocalCuid;
            string username = RequestValue(ctx, "username") ?? LocalUsername;
            string email = RequestValue(ctx, "email") ?? LocalEmail;
            string token = RequestValue(ctx, "token", "autoToken", "accessToken") ?? LocalToken;
            int loginType = RequestIntValue(ctx, "loginType") ?? SteamLoginType;
            long id = RequestLongValue(ctx, "cuid", "uid", "userId", "id") ?? 1;

            return new
            {
                id,
                cuid,
                username,
                loginType,
                code = RequestValue(ctx, "code") ?? "0",
                email,
                autoToken = token,
                token,
                bindDevStat = 0,
                idStat = 0,
                firstLgn = 0,
                bindDevMsg = string.Empty,
                realNameMethod = 0,
                thirdNickName = RequestValue(ctx, "thirdNickName", "nickname", "nickName") ?? username,
                bindDevSwitch = 0,
                realNameUrl = string.Empty,
                realNameKey = string.Empty
            };
        }

        private static string? FirstQueryValue(HttpContext ctx, string key)
        {
            return ctx.Request.Query.TryGetValue(key, out var values) ? values.FirstOrDefault() : null;
        }

        // AscNet policy: CN account login creates an account on first use. Existing
        // credentials must match; no separate SDK registration contract is assumed.
        // Compatibility metadata only; local account tokens are not expired or rotated.
        private const int LocalSdkExpiryHintSeconds = 30 * 24 * 60 * 60;
        // Maintainer-authorized AscNet SDK compatibility value, not a verified account age.
        private const int CnSdkCompatibilityAge = 21;

        private static object CnThirdLoginPolicy() => new Dictionary<string, object>
        {
            ["wechat"] = new { enabled = 0 }, ["qq"] = new { enabled = 0 },
            ["phone"] = new { enabled = 1 }, ["tourist"] = new { enabled = 0 },
            ["phoneQk"] = new { enabled = 0 }, ["accReg"] = new { enabled = 0 },
            ["accLogin"] = new { enabled = 1 }, ["qrLogin"] = new { enabled = 0 },
            ["apple"] = new { enabled = 0 }, ["taptap"] = new { enabled = 0 }
        };

        private static SdkTenant ResolveTenant(HttpContext ctx)
        {
            string? package = RequestValue(ctx, "pkg");
            if (!string.IsNullOrEmpty(package))
                return package is "com.kurogame.haru.hero" or "com.kurogame.haru.kuro"
                    ? SdkTenant.Cn
                    : SdkTenant.GlobalLocal;
            string host = ctx.Request.Headers["X-Forwarded-Host"].FirstOrDefault() ?? ctx.Request.Host.Host;
            bool isCn = host.Split(':')[0].ToLowerInvariant() is "sdkapi.kurogame.com" or "sdkapi2.kurogame.com" or "sdkapi3.kurogame.com" or "sdkapi.kurogame.xyz"
                || string.Equals(RequestValue(ctx, "region"), "cn", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(ctx.Request.Headers["Kr-ProjectId"].FirstOrDefault() ?? RequestValue(ctx, "projectId"), "G148", StringComparison.Ordinal)
                    && string.Equals(ctx.Request.Headers["Kr-ProductId"].FirstOrDefault() ?? RequestValue(ctx, "productId"), "A1393", StringComparison.Ordinal));
            return isCn ? SdkTenant.Cn : SdkTenant.GlobalLocal;
        }

        private static IResult InvalidCredentials() => Results.Json(new { code = -1, msg = "Invalid credentials", data = new { } });

        private static IResult HandleAccountLogin(HttpContext ctx) => IsAndroidLocalSdk(ctx)
            ? (ResolveTenant(ctx) == SdkTenant.Cn ? HandleAndroidPasswordLogin(ctx) : InvalidCredentials())
            : ResolveTenant(ctx) switch
        {
            SdkTenant.GlobalLocal => InvalidCredentials(),
            SdkTenant.Cn => HandleCnAccountLogin(ctx),
            _ => throw new UnreachableException()
        };

        private static IResult HandleCnAccountLogin(HttpContext ctx)
        {
            if (!AccountController.TryCheckSharedAuthRateLimit(ctx))
                return Results.Json(new { code = -1, msg = "Too many requests", data = new { } }, statusCode: StatusCodes.Status429TooManyRequests);
            string? username = RequestValue(ctx, "loginName");
            string? password = RequestValue(ctx, "password");
            if (string.IsNullOrWhiteSpace(username) || username.Length > 128 || username.Any(char.IsControl)
                || string.IsNullOrEmpty(password) || password.Length > 256)
                return InvalidCredentials();
            Account? account = Account.FromUsername(username, password);
            if (account is null)
            {
                if (Account.FromUsername(username) is not null)
                    return InvalidCredentials();
                try
                {
                    // Persist the submitted SDK credential without assuming a client password transform.
                    account = Account.Create(username, password);
                }
                catch (ArgumentException)
                {
                    // Another registration may have completed after the initial lookup.
                    account = Account.FromUsername(username, password);
                }
            }
            if (account is null)
                return InvalidCredentials();
            return CnLoginResponse(ctx, account);
        }

        private static IResult HandleAutoLogin(HttpContext ctx)
        {
            if (IsAndroidLocalSdk(ctx))
            {
                if (!AndroidRequestWithinLimit(ctx) || !AccountController.TryAndroidSdkLogin(ctx))
                    return InvalidCredentials();
                return ResolveTenant(ctx) == SdkTenant.Cn && CnAccountFromAutoToken(RequestValue(ctx, "autoToken", "token")) is not null
                    ? HandleCnAutoLogin(ctx)
                    : HandleAndroidAutoLogin(ctx);
            }
            return ResolveTenant(ctx) switch
            {
                SdkTenant.GlobalLocal => HandleLogin(ctx),
                SdkTenant.Cn => HandleCnAutoLogin(ctx),
                _ => throw new UnreachableException()
            };
        }

        private static Account? CnAccountFromAutoToken(string? autoToken)
        {
            string? accountToken = ParseCnAutoToken(autoToken) switch
            {
                ParsedCnAutoToken.Raw(string token) => token,
                ParsedCnAutoToken.Wrapped(string token, _) => token,
                ParsedCnAutoToken.Invalid => null,
                _ => throw new UnreachableException()
            };
            return accountToken is null ? null : Account.FromToken(accountToken);
        }

        private static IResult HandleCnAutoLogin(HttpContext ctx)
        {
            if (!AccountController.TryCheckSharedAuthRateLimit(ctx))
                return Results.Json(new { code = -1, msg = "Too many requests", data = new { } }, statusCode: StatusCodes.Status429TooManyRequests);
            string? token = RequestValue(ctx, "autoToken", "token");
            if (string.IsNullOrEmpty(token) || token.Length > 512)
                return InvalidCredentials();
            Account? account = CnAccountFromAutoToken(token);
            if (account is null)
                return InvalidCredentials();
            return CnLoginResponse(ctx, account);
        }

        private static ParsedCnAutoToken ParseCnAutoToken(string? autoToken)
        {
            if (string.IsNullOrEmpty(autoToken))
                return new ParsedCnAutoToken.Invalid();
            if (!autoToken.Contains('.'))
                return new ParsedCnAutoToken.Raw(autoToken);
            string[] parts = autoToken.Split('.');
            // The SDK wrapper is transport metadata. AscNet does not expire the persisted token.
            if (parts.Length == 3
                && parts[0] == "0"
                && !string.IsNullOrEmpty(parts[1])
                && long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long expiry))
                return new ParsedCnAutoToken.Wrapped(parts[1], expiry);
            return new ParsedCnAutoToken.Invalid();
        }

        private static IResult CnLoginResponse(HttpContext ctx, Account account)
        {
            long sdkExpiryHint = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + LocalSdkExpiryHintSeconds;
            return Results.Json(new { code = 0, msg = "登录成功", data = new Dictionary<string, object>
            {
                ["id"] = account.Uid, ["cuid"] = account.Uid.ToString(), ["username"] = account.Username,
                // Dictionary keys preserve both client spellings without case-insensitive CLR property collisions.
                ["sdkuserid"] = account.Uid.ToString(), ["sdkUserId"] = account.Uid.ToString(),
                ["loginType"] = RequestIntValue(ctx, "loginType") ?? 0, ["code"] = account.Token,
                ["age"] = CnSdkCompatibilityAge, ["showPaw"] = false,
                ["email"] = $"{account.Username}@ascnet.local", ["token"] = account.Token, ["accessToken"] = account.Token,
                ["autoToken"] = FormattableString.Invariant($"0.{account.Token}.{sdkExpiryHint}"), ["autoTokenStatus"] = true,
                ["phoneToken"] = account.Token,
                ["phoneCheck"] = 0, ["phone"] = account.Username,
                ["bindDevStat"] = 0, ["idStat"] = 0, ["firstLgn"] = 0, ["bindDevMsg"] = string.Empty,
                ["realNameMethod"] = 0, ["thirdNickName"] = account.Username, ["bindDevSwitch"] = 0,
                ["realNameUrl"] = string.Empty, ["realNameKey"] = string.Empty
            } });
        }

        private static string? RequestValue(HttpContext ctx, params string[] keys)
        {
            foreach (string key in keys)
            {
                string? queryValue = FirstQueryValue(ctx, key);
                if (!string.IsNullOrEmpty(queryValue))
                    return queryValue;
            }

            if (!ctx.Request.HasFormContentType)
                return null;

            IFormCollection form = ctx.Request.ReadFormAsync().GetAwaiter().GetResult();
            foreach (string key in keys)
            {
                if (form.TryGetValue(key, out var values))
                {
                    string? value = values.FirstOrDefault();
                    if (!string.IsNullOrEmpty(value))
                        return value;
                }
            }

            return null;
        }

        private static int? RequestIntValue(HttpContext ctx, params string[] keys)
        {
            string? value = RequestValue(ctx, keys);
            return int.TryParse(value, out int parsed) ? parsed : null;
        }

        private static long? RequestLongValue(HttpContext ctx, params string[] keys)
        {
            string? value = RequestValue(ctx, keys);
            return long.TryParse(value, out long parsed) ? parsed : null;
        }
    }
}
