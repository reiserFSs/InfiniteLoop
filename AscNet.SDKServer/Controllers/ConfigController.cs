using System.Globalization;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.SDKServer.Models;
using AscNet.Table.V2.client.functional;
using AscNet.Table.V2.share.lotto;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AscNet.SDKServer.Controllers
{
    internal class ConfigController : IRegisterable
    {
        private static readonly Dictionary<string, ServerVersionConfig> versions = new();
        private static readonly System.Text.RegularExpressions.Regex GateRegionRegex =
            new(@"\{origin\}/api/Login/Login(?!-)", System.Text.RegularExpressions.RegexOptions.Compiled);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedCompressedPayload> NoticeHtmlCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (byte[] Bytes, string MediaType, string ETag)> NoticePicCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Package, string Version, bool Android, string Origin, bool Debug, bool Inspector, string RegionName), CachedCompressedPayload> ConfigTabCache = new();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Version, string Package, string Region), CachedCompressedPayload> GameNoticeCache = new();
        private sealed record NoticeDirsCache(string Root, string[] Dirs);
        private static volatile NoticeDirsCache? CachedNoticeVersionDirs;
        // Configs/Notices/aliases.json ({"7.0.0": "4.9.0"}): the server packer stores identical notice version folders once
        // and lists the left-out versions here, so they are answered from the kept folder (Android/server_parts.py).
        private const string NoticeAliasesFileName = "aliases.json";
        private sealed record NoticeAliasesCache(string Root, IReadOnlyDictionary<string, string> Aliases);
        private static volatile NoticeAliasesCache? CachedNoticeAliases;

        private sealed class CachedCompressedPayload
        {
            public readonly byte[] Raw;
            public readonly byte[] Gzip;
            public readonly byte[] Brotli;
            public readonly string ContentType;
            public readonly string ETag;
            public readonly string? Text;

            public CachedCompressedPayload(byte[] raw, string contentType, string? text = null)
            {
                Raw = raw;
                ContentType = contentType;
                Gzip = CompressGzip(raw);
                Brotli = CompressBrotli(raw);
                ETag = ComputeWeakETag(raw);
                Text = text;
            }

            internal static string ComputeWeakETag(byte[] data)
            {
                Span<byte> hash = stackalloc byte[32];
                System.Security.Cryptography.SHA256.HashData(data, hash);
                return $"W/\"{Convert.ToHexString(hash[..8])}\"";
            }

            public static CachedCompressedPayload FromText(string text, string contentType) =>
                new(System.Text.Encoding.UTF8.GetBytes(text), contentType, text);

            private static byte[] CompressGzip(byte[] raw)
            {
                using MemoryStream ms = new(Math.Max(256, raw.Length / 4));
                using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                    gz.Write(raw, 0, raw.Length);
                return ms.ToArray();
            }

            private static byte[] CompressBrotli(byte[] raw)
            {
                using MemoryStream ms = new(Math.Max(256, raw.Length / 5));
                using (var br = new System.IO.Compression.BrotliStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                    br.Write(raw, 0, raw.Length);
                return ms.ToArray();
            }

            internal static bool MatchesIfNoneMatch(string ifNoneMatch, string weakETag)
            {
                if (string.IsNullOrEmpty(ifNoneMatch))
                    return false;
                ReadOnlySpan<char> target = weakETag.AsSpan();
                if (target.StartsWith("W/", StringComparison.Ordinal))
                    target = target[2..];

                ReadOnlySpan<char> span = ifNoneMatch.AsSpan();
                while (!span.IsEmpty)
                {
                    int comma = span.IndexOf(',');
                    ReadOnlySpan<char> part = (comma < 0 ? span : span[..comma]).Trim();
                    span = comma < 0 ? ReadOnlySpan<char>.Empty : span[(comma + 1)..];
                    if (part.IsEmpty)
                        continue;
                    if (part.SequenceEqual("*"))
                        return true;
                    if (part.StartsWith("W/", StringComparison.Ordinal))
                        part = part[2..];
                    if (part.SequenceEqual(target))
                        return true;
                }
                return false;
            }

            private static bool AcceptsEncoding(string acceptEncoding, string encoding)
            {
                if (string.IsNullOrEmpty(acceptEncoding))
                    return false;
                ReadOnlySpan<char> span = acceptEncoding.AsSpan();
                while (!span.IsEmpty)
                {
                    int comma = span.IndexOf(',');
                    ReadOnlySpan<char> item = (comma < 0 ? span : span[..comma]).Trim();
                    span = comma < 0 ? ReadOnlySpan<char>.Empty : span[(comma + 1)..];
                    if (item.IsEmpty)
                        continue;
                    int semi = item.IndexOf(';');
                    ReadOnlySpan<char> token = (semi < 0 ? item : item[..semi]).Trim();
                    if (!token.Equals(encoding.AsSpan(), StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (semi < 0)
                        return true;
                    ReadOnlySpan<char> rest = item[(semi + 1)..];
                    bool disallowed = false;
                    while (!rest.IsEmpty)
                    {
                        int nextSemi = rest.IndexOf(';');
                        ReadOnlySpan<char> param = (nextSemi < 0 ? rest : rest[..nextSemi]).Trim();
                        rest = nextSemi < 0 ? ReadOnlySpan<char>.Empty : rest[(nextSemi + 1)..];
                        if (param.StartsWith("q=", StringComparison.OrdinalIgnoreCase)
                            && double.TryParse(param[2..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double q)
                            && q <= 0)
                        {
                            disallowed = true;
                            break;
                        }
                    }
                    return !disallowed;
                }
                return false;
            }

            public IResult ToHttpResult(HttpContext ctx)
            {
                ctx.Response.Headers.Vary = "Accept-Encoding";
                ctx.Response.Headers.ETag = ETag;
                if (MatchesIfNoneMatch(ctx.Request.Headers.IfNoneMatch.ToString(), ETag))
                    return Results.StatusCode(StatusCodes.Status304NotModified);
                string accept = ctx.Request.Headers.AcceptEncoding.ToString();
                if (AcceptsEncoding(accept, "br") && Brotli.Length < Raw.Length)
                {
                    ctx.Response.Headers.ContentEncoding = "br";
                    return Results.Bytes(Brotli, ContentType);
                }
                if (AcceptsEncoding(accept, "gzip") && Gzip.Length < Raw.Length)
                {
                    ctx.Response.Headers.ContentEncoding = "gzip";
                    return Results.Bytes(Gzip, ContentType);
                }
                return Results.Bytes(Raw, ContentType);
            }
        }

        static ConfigController()
        {
            versions = JsonConvert.DeserializeObject<Dictionary<string, ServerVersionConfig>>(File.ReadAllText(JsonSnapshot.ResolvePath("Configs/version_config.json")))!;
        }

        public static void Register(WebApplication app)
        {
            app.MapGet("/prod/client/config/{package}/{version}/standalone/config.tab", ServeConfigRequest);
            app.MapGet("/prod/client/config/{cdnKey}/{package}/{version}/standalone/config.tab", ServeConfigRequest);
            app.MapGet("/prod/client/config/{package}/{version}/android/config.tab", ServeConfigRequest);
            app.MapGet("/prod/client/config/{cdnKey}/{package}/{version}/android/config.tab", ServeConfigRequest);

            app.MapGet("/prod/client/notice/config/{package}/{version}/LoginNotice.json", HandleLoginNoticeRequest);
            app.MapGet("/prod/client/notice/config/{cdnKey}/{package}/{version}/LoginNotice.json", HandleLoginNoticeRequest);
            app.MapGet("/prod/client/notice/{package}/{version}/standalone/LoginNotice.json", HandleLoginNoticeRequest);
            app.MapGet("/prod/client/notice/{cdnKey}/{package}/{version}/standalone/LoginNotice.json", HandleLoginNoticeRequest);
            app.MapGet("/prod/client/notice/config/{package}/{version}/ScrollTextNotice.json", HandleScrollTextNoticeRequest);
            app.MapGet("/prod/client/notice/config/{cdnKey}/{package}/{version}/ScrollTextNotice.json", HandleScrollTextNoticeRequest);
            app.MapGet("/prod/client/notice/{package}/{version}/standalone/ScrollTextNotice.json", HandleScrollTextNoticeRequest);
            app.MapGet("/prod/client/notice/{cdnKey}/{package}/{version}/standalone/ScrollTextNotice.json", HandleScrollTextNoticeRequest);
            app.MapGet("/prod/client/notice/config/{package}/{version}/ScrollPicNotice.json", ServeScrollPicNoticeRequest);
            app.MapGet("/prod/client/notice/config/{cdnKey}/{package}/{version}/ScrollPicNotice.json", ServeScrollPicNoticeRequest);
            app.MapGet("/prod/client/notice/{package}/{version}/standalone/ScrollPicNotice.json", ServeScrollPicNoticeRequest);
            app.MapGet("/prod/client/notice/{cdnKey}/{package}/{version}/standalone/ScrollPicNotice.json", ServeScrollPicNoticeRequest);
            app.MapGet("/prod/client/notice/config/{package}/{version}/GameNotice.json", ServeGameNoticeRequest);
            app.MapGet("/prod/client/notice/config/{cdnKey}/{package}/{version}/GameNotice.json", ServeGameNoticeRequest);
            app.MapGet("/prod/client/notice/{package}/{version}/standalone/GameNotice.json", ServeGameNoticeRequest);
            app.MapGet("/prod/client/notice/{cdnKey}/{package}/{version}/standalone/GameNotice.json", ServeGameNoticeRequest);
            app.MapGet("/prod/client/notice/config/{package}/{version}/SecondMenuNotice.json", HandleSecondMenuNoticeRequest);
            app.MapGet("/prod/client/notice/config/{cdnKey}/{package}/{version}/SecondMenuNotice.json", HandleSecondMenuNoticeRequest);
            app.MapGet("/prod/client/notice/{package}/{version}/standalone/SecondMenuNotice.json", HandleSecondMenuNoticeRequest);
            app.MapGet("/prod/client/notice/{cdnKey}/{package}/{version}/standalone/SecondMenuNotice.json", HandleSecondMenuNoticeRequest);
            app.MapGet("/prod/client/notice/config/{package}/{version}/PopUpPicNotice.json", HandlePopUpPicNoticeRequest);
            app.MapGet("/prod/client/notice/config/{cdnKey}/{package}/{version}/PopUpPicNotice.json", HandlePopUpPicNoticeRequest);
            app.MapGet("/prod/client/notice/{package}/{version}/standalone/PopUpPicNotice.json", HandlePopUpPicNoticeRequest);
            app.MapGet("/prod/client/notice/{cdnKey}/{package}/{version}/standalone/PopUpPicNotice.json", HandlePopUpPicNoticeRequest);
            app.MapGet("/prod/client/notice/pic/{fileName}", HandleNoticePicRequest);
            app.MapGet("/prod/client/notice/html/{fileName}", HandleNoticeHtmlRequest);


            // Client log/feedback uploads (EN and TW) are accepted and discarded locally.
            app.Map("/feedback", () => "1");
        }

        private static IResult ServeConfigRequest(HttpContext ctx) =>
            GetCachedConfigPayload(ctx) is { } cached ? cached.ToHttpResult(ctx) : Results.Text(string.Empty);

        private static string HandleConfigRequest(HttpContext ctx) =>
            GetCachedConfigPayload(ctx)?.Text ?? string.Empty;

        private static CachedCompressedPayload? GetCachedConfigPayload(HttpContext ctx)
        {
            string package = GetRouteValue(ctx, "package");
            bool android = ctx.Request.Path.Value?.EndsWith("/android/config.tab", StringComparison.OrdinalIgnoreCase) == true;
            string? androidRegion = android ? ClientRegions.AndroidRegionFromPackage(package) : null;
            if (android && androidRegion is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return null;
            }
            if (android && androidRegion is not null)
                package = CanonicalAndroidPackage(androidRegion);
            string version = GetRouteValue(ctx, "version");
            string publicHttpOrigin = PublicHttpOrigin(ctx);
            bool debugFlag = Common.Common.config.Client.Debug;
            bool inspectorFlag = Common.Common.config.Client.ShowInspector;
            string regionName = Common.Common.config.GameServer.RegionName ?? string.Empty;

            var cacheKey = (package, version, android, publicHttpOrigin, debugFlag, inspectorFlag, regionName);
            if (!ConfigTabCache.TryGetValue(cacheKey, out CachedCompressedPayload? cached))
            {
                bool currentClient = IsVersionAtLeast(version, 4, 5, 0);
                ServerVersionConfig versionConfig = GetVersionConfig(version);
                versionConfig = versionConfig.Packages?.GetValueOrDefault(package) ?? versionConfig;

                List<RemoteConfig> remoteConfigs = new();
                if (versionConfig.ConfigRows is not null)
                    remoteConfigs.AddRange(versionConfig.ConfigRows.Select(row => new RemoteConfig { Key = row.Key, Type = row.Type, Value = GateRegionRows(row.Value, ClientRegions.FromPackage(package)).Replace("{origin}", publicHttpOrigin) }));
                else if (currentClient)
                    AddCurrentClientConfig(remoteConfigs, package, version, versionConfig, publicHttpOrigin);
                else
                    AddLegacyClientConfig(remoteConfigs, package, version, versionConfig, publicHttpOrigin);

                if (androidRegion is not null)
                {
                    string originGate = $"{publicHttpOrigin}/api/Login/Login";
                    string gate = $"{originGate}-{androidRegion}-android";
                    foreach (RemoteConfig row in remoteConfigs.Where(row => row.Key is "ServerListStr" or "ChannelServerListStr"))
                        row.Value = System.Text.RegularExpressions.Regex.Replace(row.Value,
                            System.Text.RegularExpressions.Regex.Escape(originGate) + @"(?:-[a-z]{2})?(?=$|[|#\s])", gate);
                }

                // Local research switches (config.json "Client"); the stock rows stay authoritative otherwise.
                if (debugFlag)
                    remoteConfigs.SetConfig("Debug", true);
                if (inspectorFlag)
                    remoteConfigs.SetConfig("IsShowInspector", true);

                string serializedObject = TsvTool.SerializeObject(remoteConfigs);
                cached = CachedCompressedPayload.FromText(serializedObject, "text/plain; charset=utf-8");
                if (ConfigTabCache.Count >= 256)
                    ConfigTabCache.Clear();
                ConfigTabCache.TryAdd(cacheKey, cached);
            }

            return cached;
        }

        private static string CanonicalAndroidPackage(string region) => region switch
        {
            "cn" => "com.kurogame.haru.kuro",
            _ => $"com.kurogame.punishing.grayraven.{region}"
        };

        // A regional package's gate is /api/Login/Login-<region> so the game server learns which region's tables its client has
        // (ClientRegions); the rows stay region-neutral (`{origin}/api/Login/Login`) and CN rows already name Login-cn.
        private static string GateRegionRows(string value, string? region) =>
            region is null ? value : GateRegionRegex.Replace(value, "{origin}/api/Login/Login-" + region);

        // InfiniteLoop's own free notice (FreeNotice, compiled in) replaces the single-slot login and scrolling-text notices and
        // leads the in-game list, so editing or deleting the Notices/ fixtures cannot remove it. Kuro's captured notices stay untouched.
        private static string NoticeRegion(HttpContext ctx) =>
            ClientRegions.FromPackage(ctx.Request.RouteValues["package"] as string) ?? ClientRegions.Default;

        private static string HandleLoginNoticeRequest(HttpContext ctx) =>
            FreeNotice.LoginNotice(NoticeRegion(ctx)).ToString(Formatting.None);

        private static string HandleScrollTextNoticeRequest(HttpContext ctx) =>
            FreeNotice.ScrollTextNotice(NoticeRegion(ctx)).ToString(Formatting.None);

        private static readonly Lazy<string?> SelfChoiceLottoSkipId = new(() =>
            TableReaderV2.Parse<SkipFunctionalTable>()
                .FirstOrDefault(row => string.Equals(row.UiName, "SkipToSelfChoiceLotto", StringComparison.Ordinal))
                ?.SkipId.ToString(CultureInfo.InvariantCulture));

        private static readonly Lazy<JObject?> SelfChoiceLottoBannerTemplate = new(FindSelfChoiceLottoBannerTemplate);

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Version, string Package, long UtcMinute, long LottoTimeId, long LottoStart, long LottoEnd), CachedCompressedPayload> ScrollPicNoticeCache = new();

        private static IResult ServeScrollPicNoticeRequest(HttpContext ctx) =>
            GetCachedScrollPicPayload(ctx).ToHttpResult(ctx);

        private static string HandleScrollPicNoticeRequest(HttpContext ctx) =>
            GetCachedScrollPicPayload(ctx).Text!;

        private static CachedCompressedPayload GetCachedScrollPicPayload(HttpContext ctx)
        {
            string version = GetRouteValue(ctx, "version");
            string package = GetRouteValue(ctx, "package");
            DateTimeOffset now = DateTimeOffset.UtcNow;
            long minute = now.ToUnixTimeSeconds() / 60;
            ActivityScheduleEntry? openSchedule = IsVersionAtLeast(version, 4, 7, 0) ? FindOpenSelfChoiceLottoSchedule(now) : null;
            var key = (version, package, minute, openSchedule?.Id ?? 0L, openSchedule?.StartTime ?? 0L, openSchedule?.EndTime ?? 0L);
            if (!ScrollPicNoticeCache.TryGetValue(key, out CachedCompressedPayload? cached))
            {
                string json = TryReadNoticeFixture(ctx, "ScrollPicNotice.json", out string fixtureJson)
                    ? AppendOpenSelfChoiceLottoBanners(fixtureJson, version, now)
                    : Serialize(null);
                cached = CachedCompressedPayload.FromText(json, "text/plain; charset=utf-8");
                if (ScrollPicNoticeCache.Count > 64)
                    ScrollPicNoticeCache.Clear();
                ScrollPicNoticeCache.TryAdd(key, cached);
            }
            return cached;
        }

        // AscNet policy: keep the official 4.7 Fleeting Memories ScrollPicNotice banner visible on >=4.7 clients
        // whenever the self-choice coating lottery (LottoPrimary) is open, without mutating synced notice fixtures.
        internal static string AppendOpenSelfChoiceLottoBanners(string fixtureJson, string version, DateTimeOffset now)
        {
            if (!IsVersionAtLeast(version, 4, 7, 0))
                return fixtureJson;

            ActivityScheduleEntry? openSchedule = FindOpenSelfChoiceLottoSchedule(now);
            string? skipId = SelfChoiceLottoSkipId.Value;
            JObject? template = SelfChoiceLottoBannerTemplate.Value;
            if (openSchedule is null || string.IsNullOrEmpty(skipId) || template is null)
                return fixtureJson;

            if (JToken.Parse(fixtureJson) is not JObject notice || notice.Value<JArray>("Content") is not { } content)
                return fixtureJson;

            long nowUnix = now.ToUnixTimeSeconds();
            foreach (JObject existing in content.OfType<JObject>())
            {
                if (existing.Value<string>("JumpType") != "2" || existing.Value<string>("JumpAddr") != skipId)
                    continue;
                long existingBegin = existing.Value<long?>("BeginTime") ?? 0;
                long existingEnd = existing.Value<long?>("EndTime") ?? 0;
                if ((existingBegin <= 0 || nowUnix >= existingBegin) && (existingEnd <= 0 || nowUnix <= existingEnd))
                    return fixtureJson;
            }

            (long beginTime, long endTime) = ActivityScheduleService.ClientWindow(openSchedule.Value.StartTime, openSchedule.Value.EndTime, now);
            int nextId = content.OfType<JObject>()
                .Select(item => item.Value<int?>("Id") ?? -1)
                .DefaultIfEmpty(-1)
                .Max() + 1;

            JObject banner = (JObject)template.DeepClone();
            banner["Id"] = nextId;
            banner["BeginTime"] = beginTime;
            banner["EndTime"] = endTime;
            banner["AppearanceDay"] = new JArray();
            banner["AppearanceCondition"] = new JArray();
            banner["DisappearanceCondition"] = new JArray();
            banner["AppearanceTime"] = new JArray();
            content.Add(banner);

            long modifyTime = notice.Value<long?>("ModifyTime") ?? 0;
            notice["ModifyTime"] = Math.Max(modifyTime + 1, beginTime);
            return notice.ToString(Formatting.None);
        }

        private static ActivityScheduleEntry? FindOpenSelfChoiceLottoSchedule(DateTimeOffset now)
        {
            foreach (LottoPrimaryTable primary in TableReaderV2.Parse<LottoPrimaryTable>())
            {
                if (primary.LottoIdList.Count < 2 || primary.TimeId is not int timeId || timeId <= 0)
                    continue;
                if (ActivityScheduleService.TryGet(timeId, out ActivityScheduleEntry schedule) && schedule.IsOpen(now))
                    return schedule;
            }

            return null;
        }

        private static JObject? FindSelfChoiceLottoBannerTemplate()
        {
            string? skipId = SelfChoiceLottoSkipId.Value;
            if (string.IsNullOrEmpty(skipId))
                return null;

            foreach (string directory in NoticeVersionDirectories())
            {
                string path = Path.Combine(directory, "ScrollPicNotice.json");
                if (!File.Exists(path))
                    continue;
                if (JToken.Parse(File.ReadAllText(path)) is not JObject notice
                    || notice.Value<JArray>("Content") is not { } content)
                    continue;
                foreach (JObject entry in content.OfType<JObject>())
                {
                    if (entry.Value<string>("JumpType") == "2"
                        && entry.Value<string>("JumpAddr") == skipId
                        && !string.IsNullOrWhiteSpace(entry.Value<string>("PicAddr")))
                        return (JObject)entry.DeepClone();
                }
            }

            return null;
        }

        private static IResult ServeGameNoticeRequest(HttpContext ctx) =>
            GetCachedGameNoticePayload(ctx).ToHttpResult(ctx);

        private static string HandleGameNoticeRequest(HttpContext ctx) =>
            GetCachedGameNoticePayload(ctx).Text!;

        private static CachedCompressedPayload GetCachedGameNoticePayload(HttpContext ctx)
        {
            string version = GetRouteValue(ctx, "version");
            string package = GetRouteValue(ctx, "package");
            string region = NoticeRegion(ctx);
            var key = (version, package, region);
            if (!GameNoticeCache.TryGetValue(key, out CachedCompressedPayload? cached))
            {
                JArray notices = TryReadNoticeFixture(ctx, "GameNotice.json", out string fixtureJson) ? JArray.Parse(fixtureJson) : new JArray();
                notices.Insert(0, FreeNotice.GameNotice(region));
                cached = CachedCompressedPayload.FromText(notices.ToString(Formatting.None), "text/plain; charset=utf-8");
                if (GameNoticeCache.Count >= 128)
                    GameNoticeCache.Clear();
                GameNoticeCache.TryAdd(key, cached);
            }
            return cached;
        }

        private static string HandleSecondMenuNoticeRequest(HttpContext ctx)
        {
            if (TryReadNoticeFixture(ctx, "SecondMenuNotice.json", out string fixtureJson))
                return fixtureJson;

            return Serialize(null);
        }

        private static string HandlePopUpPicNoticeRequest(HttpContext ctx)
        {
            if (TryReadNoticeFixture(ctx, "PopUpPicNotice.json", out string fixtureJson))
                return fixtureJson;

            return Serialize(null);
        }

        private static IResult HandleNoticePicRequest(HttpContext ctx)
        {
            string fileName = Path.GetFileName(GetRouteValue(ctx, "fileName"));
            if (!NoticePicCache.TryGetValue(fileName, out var cachedPic))
            {
                bool found = false;
                foreach (string versionDirectory in NoticeVersionDirectories())
                {
                    string path = Path.Combine(versionDirectory, "client", "notice", "pic", fileName);
                    if (File.Exists(path))
                    {
                        byte[] image = File.ReadAllBytes(path);
                        string mediaType = NoticeImageMediaType(image);
                        string etag = CachedCompressedPayload.ComputeWeakETag(image);
                        cachedPic = (image, mediaType, etag);
                        if (NoticePicCache.Count < 64)
                            NoticePicCache.TryAdd(fileName, cachedPic);
                        found = true;
                        break;
                    }
                }
                if (!found)
                    return Results.NotFound();
            }

            ctx.Response.Headers.ETag = cachedPic.ETag;
            if (CachedCompressedPayload.MatchesIfNoneMatch(ctx.Request.Headers.IfNoneMatch.ToString(), cachedPic.ETag))
                return Results.StatusCode(StatusCodes.Status304NotModified);
            return Results.Bytes(cachedPic.Bytes, cachedPic.MediaType);
        }

        private static string NoticeImageMediaType(ReadOnlySpan<byte> image)
        {
            if (image.Length >= 8
                && image[0] == 0x89
                && image[1] == 0x50
                && image[2] == 0x4E
                && image[3] == 0x47
                && image[4] == 0x0D
                && image[5] == 0x0A
                && image[6] == 0x1A
                && image[7] == 0x0A)
            {
                return "image/png";
            }

            if (image.Length >= 12
                && image[..4].SequenceEqual("RIFF"u8)
                && image.Slice(8, 4).SequenceEqual("WEBP"u8))
            {
                return "image/webp";
            }

            return "application/octet-stream";
        }

        private static IResult HandleNoticeHtmlRequest(HttpContext ctx)
        {
            string fileName = Path.GetFileName(GetRouteValue(ctx, "fileName"));
            if (!fileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                return Results.NotFound();
            if (FreeNotice.RegionFromHtmlName(fileName) is { } freeRegion)
                return Results.Text(FreeNotice.NoticeHtml(freeRegion), "text/html; charset=utf-8");

            if (NoticeHtmlCache.TryGetValue(fileName, out CachedCompressedPayload? cachedHtml))
                return cachedHtml.ToHttpResult(ctx);

            foreach (string versionDirectory in NoticeVersionDirectories())
            {
                string path = Path.Combine(versionDirectory, "client", "notice", "html", fileName);
                if (File.Exists(path))
                {
                    byte[] raw = File.ReadAllBytes(path);
                    var payload = new CachedCompressedPayload(raw, "text/html; charset=utf-8");
                    if (NoticeHtmlCache.Count < 64)
                        NoticeHtmlCache.TryAdd(fileName, payload);
                    return payload.ToHttpResult(ctx);
                }
            }

            if (TryBuildNoticeHtml(fileName, out string html))
                return Results.Text(html, "text/html; charset=utf-8");

            return Results.NotFound();
        }

        private static string[] NoticeVersionDirectories()
        {
            string noticesRoot = JsonSnapshot.ResolveDirectoryPath(Path.Combine("Configs", "Notices"));
            NoticeDirsCache? cached = CachedNoticeVersionDirs;
            if (cached is not null && string.Equals(cached.Root, noticesRoot, StringComparison.Ordinal))
                return cached.Dirs;

            if (!Directory.Exists(noticesRoot))
                return Array.Empty<string>();

            // Version sets, then each one's per-package (region) sets, so their pictures and html pages resolve too.
            string[] versionDirectories = Directory.GetDirectories(noticesRoot).OrderByDescending(Path.GetFileName).ToArray();
            string[] all = versionDirectories.Concat(versionDirectories.SelectMany(dir => Directory.GetDirectories(dir).Where(sub => Path.GetFileName(sub) != "client"))).ToArray();
            CachedNoticeVersionDirs = new NoticeDirsCache(noticesRoot, all);
            return all;
        }

        private static bool TryGetNoticeVersionDirectory(string version, out string versionDirectory)
        {
            string noticesRoot = JsonSnapshot.ResolveDirectoryPath(Path.Combine("Configs", "Notices"));
            if (!Directory.Exists(noticesRoot))
            {
                versionDirectory = string.Empty;
                return false;
            }

            string[] topDirectories = Directory.GetDirectories(noticesRoot);
            foreach (string candidate in topDirectories)
            {
                if (string.Equals(Path.GetFileName(candidate), version, StringComparison.OrdinalIgnoreCase))
                {
                    versionDirectory = candidate;
                    return true;
                }
            }

            // A version the packer stored once under another version's folder (its own folder, when present, wins above).
            IReadOnlyDictionary<string, string> aliases = NoticeAliases(noticesRoot);
            if (aliases.TryGetValue(version, out string? aliasTarget))
            {
                foreach (string candidate in topDirectories)
                {
                    if (string.Equals(Path.GetFileName(candidate), aliasTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        versionDirectory = candidate;
                        return true;
                    }
                }
            }

            if (Version.TryParse(version, out Version? requestedVersion))
            {
                string? bestMatch = null;
                Version? bestVersion = null;
                foreach (string candidate in topDirectories)
                {
                    if (!Version.TryParse(Path.GetFileName(candidate), out Version? candidateVersion))
                        continue;
                    if (candidateVersion.CompareTo(requestedVersion) > 0)
                        continue;
                    if (bestVersion is null || candidateVersion.CompareTo(bestVersion) > 0)
                    {
                        bestVersion = candidateVersion;
                        bestMatch = candidate;
                    }
                }
                foreach ((string alias, string target) in aliases)
                {
                    if (!Version.TryParse(alias, out Version? aliasVersion) || aliasVersion > requestedVersion
                        || bestVersion is not null && aliasVersion <= bestVersion)
                        continue;

                    string? targetDirectory = Array.Find(topDirectories, directory =>
                        string.Equals(Path.GetFileName(directory), target, StringComparison.OrdinalIgnoreCase));
                    if (targetDirectory is null)
                        continue;

                    bestVersion = aliasVersion;
                    bestMatch = targetDirectory;
                }
                if (bestMatch is not null)
                {
                    versionDirectory = bestMatch;
                    return true;
                }
            }

            versionDirectory = string.Empty;
            return false;
        }

        private static IReadOnlyDictionary<string, string> NoticeAliases(string noticesRoot)
        {
            NoticeAliasesCache? cached = CachedNoticeAliases;
            if (cached is not null && string.Equals(cached.Root, noticesRoot, StringComparison.Ordinal))
                return cached.Aliases;

            Dictionary<string, string> aliases = new(StringComparer.OrdinalIgnoreCase);
            string path = Path.Combine(noticesRoot, NoticeAliasesFileName);
            if (File.Exists(path))
            {
                try
                {
                    if (JToken.Parse(File.ReadAllText(path)) is JObject map)
                    {
                        foreach (JProperty alias in map.Properties())
                        {
                            // Plain folder names only: an alias never reaches outside Configs/Notices.
                            if (alias.Value.Type == JTokenType.String && alias.Value.Value<string>() is { } target
                                && IsPlainNoticeFolderName(alias.Name) && IsPlainNoticeFolderName(target))
                                aliases[alias.Name] = target;
                        }
                    }
                }
                catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
                {
                    // Unreadable: no version is aliased, each is answered from its own folder or the nearest lower one.
                }
            }

            CachedNoticeAliases = new NoticeAliasesCache(noticesRoot, aliases);
            return aliases;
        }

        private static bool IsPlainNoticeFolderName(string name) =>
            !string.IsNullOrWhiteSpace(name)
            && name is not "." and not ".."
            && name.IndexOfAny(['/', '\\', ':']) < 0
            && string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal);

        private static bool TryBuildNoticeHtml(string fileName, out string html)
        {
            foreach (string versionDirectory in NoticeVersionDirectories())
            {
                if (TryFindLoginNoticeTitle(versionDirectory, fileName, out string title)
                    || TryFindGameNoticeTitle(versionDirectory, fileName, out title))
                {
                    html = BuildNoticeHtml(title);
                    return true;
                }
            }

            html = string.Empty;
            return false;
        }

        private static bool TryFindLoginNoticeTitle(string versionDirectory, string fileName, out string title)
        {
            string path = Path.Combine(versionDirectory, "LoginNotice.json");
            if (File.Exists(path))
            {
                JObject notice = JObject.Parse(File.ReadAllText(path));
                if (string.Equals(Path.GetFileName(notice.Value<string>("HtmlUrl") ?? string.Empty), fileName, StringComparison.OrdinalIgnoreCase))
                {
                    title = notice.Value<string>("Title") ?? "Notice";
                    return true;
                }
            }

            title = string.Empty;
            return false;
        }

        private static bool TryFindGameNoticeTitle(string versionDirectory, string fileName, out string title)
        {
            string path = Path.Combine(versionDirectory, "GameNotice.json");
            if (File.Exists(path))
            {
                foreach (JObject notice in JArray.Parse(File.ReadAllText(path)).OfType<JObject>())
                {
                    foreach (JObject content in (notice.Value<JArray>("Content") ?? new JArray()).OfType<JObject>())
                    {
                        if (string.Equals(Path.GetFileName(content.Value<string>("Url") ?? string.Empty), fileName, StringComparison.OrdinalIgnoreCase))
                        {
                            title = content.Value<string>("Title") ?? notice.Value<string>("Title") ?? "Notice";
                            return true;
                        }
                    }
                }
            }

            title = string.Empty;
            return false;
        }

        private static string BuildNoticeHtml(string title)
        {
            string encodedTitle = System.Net.WebUtility.HtmlEncode(title);
            return $$"""
                <!doctype html>
                <html>
                <head>
                    <meta charset="utf-8">
                    <meta name="viewport" content="width=device-width, initial-scale=1">
                    <title>{{encodedTitle}}</title>
                    <style>
                        body { margin: 0; padding: 24px; background: #10131a; color: #eef3ff; font-family: sans-serif; }
                        main { max-width: 720px; margin: 0 auto; }
                        h1 { font-size: 24px; line-height: 1.25; margin: 0 0 16px; }
                        p { color: #b9c2d5; font-size: 16px; line-height: 1.5; }
                    </style>
                </head>
                <body>
                    <main>
                        <h1>{{encodedTitle}}</h1>
                        <p>Please refer to the in-game notice list for event details.</p>
                    </main>
                </body>
                </html>
                """;
        }

        private static void AddLegacyClientConfig(List<RemoteConfig> remoteConfigs, string package, string version, ServerVersionConfig versionConfig, string publicHttpOrigin)
        {
            (string primaryCdns, string secondaryCdns, int channel) = GetPackageConfig(package, currentClient: false);

            remoteConfigs.AddConfig("DocumentVersion", versionConfig.DocumentVersion);
            remoteConfigs.AddConfig("LaunchModuleVersion", versionConfig.LaunchModuleVersion);
            if (versionConfig.IndexMd5 is not null)
                remoteConfigs.AddConfig("IndexMd5", versionConfig.IndexMd5);
            remoteConfigs.AddConfig("IndexSha1", versionConfig.IndexSha1);
            remoteConfigs.AddConfig("LaunchIndexSha1", versionConfig.LaunchIndexSha1);
            remoteConfigs.AddConfig("ApplicationVersion", version);
            remoteConfigs.AddConfig("Debug", true);
            remoteConfigs.AddConfig("External", true);
            remoteConfigs.AddConfig("PayCallbackUrl", $"{publicHttpOrigin}/api/XPay/KuroPayResult");
            remoteConfigs.AddConfig("PrimaryCdns", primaryCdns);
            remoteConfigs.AddConfig("SecondaryCdns", secondaryCdns);
            remoteConfigs.AddConfig("Channel", channel);
            remoteConfigs.AddConfig("CdnInvalidTime", 60);
            remoteConfigs.AddConfig("MtpEnabled", false);
            remoteConfigs.AddConfig("MemoryLimit", 2048);
            remoteConfigs.AddConfig("CloseMsgEncrypt", false);
            remoteConfigs.AddConfig("ServerListStr", $"{Common.Common.config.GameServer.RegionName}#{publicHttpOrigin}/api/Login/Login");
            remoteConfigs.AddConfig("AndroidPayCallbackUrl", $"{publicHttpOrigin}/api/XPay/HeroHgAndroidPayResult");
            remoteConfigs.AddConfig("IosPayCallbackUrl", $"{publicHttpOrigin}/api/XPay/HeroHgIosPayResult");
            remoteConfigs.AddConfig("WatermarkEnabled", false);
            remoteConfigs.AddConfig("PicComposition", "empty");
            remoteConfigs.AddConfig("DeepLinkEnabled", true);
            remoteConfigs.AddConfig("DownloadMethod", 1);
            remoteConfigs.AddConfig("PcPayCallbackList", $"{publicHttpOrigin}/api/XPay/KuroPayResult");
            remoteConfigs.AddConfig("WatermarkType", 2);
            remoteConfigs.AddConfig("ChannelServerListStr", $"1#{Common.Common.config.GameServer.RegionName}#{publicHttpOrigin}/api/Login/Login");
            remoteConfigs.AddConfig("IsHideFunc", false);
            remoteConfigs.AddConfig("IsHideFuncAndroid", false);
        }

        private static void AddCurrentClientConfig(List<RemoteConfig> remoteConfigs, string package, string version, ServerVersionConfig versionConfig, string publicHttpOrigin)
        {
            (string primaryCdns, string secondaryCdns, int channel) = GetPackageConfig(package, currentClient: true);

            remoteConfigs.AddConfig("ApplicationVersion", version);
            remoteConfigs.AddConfig("DocumentVersion", versionConfig.DocumentVersion);
            remoteConfigs.AddConfig("Debug", false);
            remoteConfigs.AddConfig("External", true);
            remoteConfigs.AddConfig("Channel", channel);
            remoteConfigs.AddConfig("PayCallbackUrl", $"{publicHttpOrigin}/api/XPay/KuroPayResult");
            remoteConfigs.AddConfig("KuroPayCallbackUrl", $"{publicHttpOrigin}/api/XPay/KuroPayResult");
            remoteConfigs.AddConfig("PrimaryCdns", primaryCdns);
            remoteConfigs.AddConfig("SecondaryCdns", secondaryCdns);
            remoteConfigs.AddConfig("CdnInvalidTime", 600);
            remoteConfigs.AddConfig("MtpEnabled", true);
            remoteConfigs.AddConfig("MemoryLimit", 2048);
            remoteConfigs.AddConfig("CloseMsgEncrypt", false);
            remoteConfigs.AddConfig("ServerListStr", CurrentServerListStr(publicHttpOrigin));
            // TW's authoritative config carries no IndexMd5; only emit it where the region publishes one.
            if (versionConfig.IndexMd5 is not null)
                remoteConfigs.AddConfig("IndexMd5", versionConfig.IndexMd5);
            remoteConfigs.AddConfig("AndroidReturnEnabled", false);
            remoteConfigs.AddConfig("AndroidPayCallbackList", $"{publicHttpOrigin}/api/XPay/HeroHgAndroidPayResult");
            remoteConfigs.AddConfig("AndroidPayCallbackUrl", $"{publicHttpOrigin}/api/XPay/HeroHgAndroidPayResult");
            remoteConfigs.AddConfig("IosPayCallbackUrl", $"{publicHttpOrigin}/api/XPay/HeroHgIosPayResult");
            remoteConfigs.AddConfig("DEEnable", true);
            remoteConfigs.AddConfig("DEFilter", "empty");
            remoteConfigs.AddConfig("IndexSha1", versionConfig.IndexSha1);
            remoteConfigs.AddConfig("WatermarkEnabled", false);
            remoteConfigs.AddConfig("PicComposition", "empty");
            remoteConfigs.AddConfig("IosPayCallbackList", $"{publicHttpOrigin}/api/XPay/HeroHgIosPayResult");
            remoteConfigs.AddConfig("LaunchModuleVersion", versionConfig.LaunchModuleVersion);
            remoteConfigs.AddConfig("LaunchIndexSha1", versionConfig.LaunchIndexSha1);
            remoteConfigs.AddConfig("DeepLinkEnabled", true);
            remoteConfigs.AddConfig("AccountCancellationEnable", false);
            remoteConfigs.AddConfig("DownloadMethod", 1);
            remoteConfigs.AddConfig("PcPayCallbackList", $"{publicHttpOrigin}/api/XPay/KuroPayResult");
            remoteConfigs.AddConfig("PcPayCallbackUrl", $"{publicHttpOrigin}/api/XPay/KuroPayResult");
            remoteConfigs.AddConfig("ParallelDownload", 1);
            remoteConfigs.AddConfig("ParallelQueueSize", "3-7");
            remoteConfigs.AddConfig("WatermarkType", 0);
            remoteConfigs.AddConfig("IsPCPayEnable", true);
            remoteConfigs.AddConfig("ChannelServerListStr", CurrentChannelServerListStr(publicHttpOrigin));
            remoteConfigs.AddConfig("IsHeXie", false);
            remoteConfigs.AddConfig("IsHideFunc", false);
            remoteConfigs.AddConfig("IsHideFuncAndroid", false);
            remoteConfigs.AddConfig("UsingXTableBehaviorNodeOptimize", true);
            remoteConfigs.AddConfig("IsUsingCDNAuth", false);
            remoteConfigs.AddConfig("AuthSignName", "sign");
            remoteConfigs.AddConfig("AuthTimeOut", 1800);
            remoteConfigs.AddConfig("AuthIsVolKey", "volcdn");
        }

        private static string CurrentServerListStr(string publicHttpOrigin)
        {
            string loginUrl = $"{publicHttpOrigin}/api/Login/Login";
            return $"NorthAmerica#{loginUrl}|Europe#{loginUrl}|Asia-Pacific#{loginUrl}";
        }

        private static string CurrentChannelServerListStr(string publicHttpOrigin)
        {
            return $"default#Globle#{publicHttpOrigin}/api/Login/Login";
        }

        private static (string PrimaryCdns, string SecondaryCdns, int Channel) GetPackageConfig(string package, bool currentClient)
        {
            return package switch
            {
                "com.kurogame.haru.kuro" => (
                    "http://prod-zspns-txcdn.kurogame.com/prod",
                    "http://prod-zspnsalicdn.kurogame.com/prod",
                    5),
                "com.kurogame.punishing.grayraven.en" or "com.kurogame.gplay.punishing.grayraven.en" when currentClient => (
                    "http://prod-encdn-ak.pgr-game.com/prod",
                    "http://prod-encdn-aliyun.kurogame.net/prod",
                    5),
                "com.kurogame.punishing.grayraven.tw" when currentClient => (
                    "http://prod-twcdn-ak.pgr-game.com/prod",
                    "http://prod-twcdn-aliyun.kurogame.net/prod",
                    5),
                "com.kurogame.pc.punishing.grayraven.en" when currentClient => (
                    "http://prod-encdn-ak.pgr-game.com/prod",
                    "http://prod-encdn-aliyun.kurogame.net/prod",
                    205),
                _ => (
                    "http://prod-encdn-ak.pgr-game.com/prod",
                    "http://prod-encdn-aliyun.kurogame.net/prod",
                    1)
            };
        }

        private static string? FirstForwardedValue(Microsoft.Extensions.Primitives.StringValues values)
        {
            if (values.Count < 1 || string.IsNullOrWhiteSpace(values[0]))
                return null;

            string? candidate = values[0]!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrEmpty(candidate) || candidate.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
                return null;
            return candidate;
        }

        private static string PublicHttpOrigin(HttpContext ctx)
        {
            string? forwardedScheme = FirstForwardedValue(ctx.Request.Headers["X-Forwarded-Proto"]);
            string scheme = forwardedScheme is "http" or "https" ? forwardedScheme : ctx.Request.Scheme;
            string? forwardedHost = FirstForwardedValue(ctx.Request.Headers["X-Forwarded-Host"]);
            string host = !string.IsNullOrEmpty(forwardedHost)
                && Uri.TryCreate($"{scheme}://{forwardedHost}", UriKind.Absolute, out Uri? parsed)
                && parsed.PathAndQuery == "/"
                && string.IsNullOrEmpty(parsed.UserInfo)
                && string.IsNullOrEmpty(parsed.Fragment)
                ? parsed.Authority
                : ctx.Request.Host.Value;
            return $"{scheme}://{host}".TrimEnd('/');
        }


        private static ServerVersionConfig GetVersionConfig(string version)
        {
            if (versions.TryGetValue(version, out ServerVersionConfig? versionConfig))
                return versionConfig;

            ServerVersionConfig? latestConfig = null;
            Version? latestVersion = null;

            foreach (var knownVersion in versions)
            {
                if (!Version.TryParse(knownVersion.Key, out Version? parsedVersion))
                    continue;

                if (latestVersion is null || parsedVersion.CompareTo(latestVersion) > 0)
                {
                    latestVersion = parsedVersion;
                    latestConfig = knownVersion.Value;
                }
            }

            return latestConfig ?? versions.First().Value;
        }

        private static bool IsVersionAtLeast(string version, int major, int minor, int patch)
        {
            return Version.TryParse(version, out Version? parsedVersion)
                && parsedVersion.CompareTo(new Version(major, minor, patch)) >= 0;
        }

        private static string GetRouteValue(HttpContext ctx, string key)
        {
            return (string)ctx.Request.RouteValues[key]!;
        }

        private static bool TryReadNoticeFixture(HttpContext ctx, string fileName, out string fixtureJson)
        {
            string version = GetRouteValue(ctx, "version");
            if (!TryGetNoticeVersionDirectory(version, out string versionDirectory))
            {
                fixtureJson = string.Empty;
                return false;
            }

            // A region's own live notice set (Notices/<version>/<package>/) wins; without one the version's set is served.
            string safePackage = Path.GetFileName(GetRouteValue(ctx, "package"));
            if (safePackage is "." or ".." || string.IsNullOrEmpty(safePackage))
                safePackage = string.Empty;
            string regionDirectory = string.IsNullOrEmpty(safePackage) ? string.Empty : Path.Combine(versionDirectory, safePackage);
            string path = Path.Combine(!string.IsNullOrEmpty(regionDirectory) && Directory.Exists(regionDirectory) ? regionDirectory : versionDirectory, fileName);
            if (!File.Exists(path))
            {
                fixtureJson = string.Empty;
                return false;
            }

            fixtureJson = File.ReadAllText(path);
            return true;
        }


        private static string Serialize(object? value)
        {
            return JsonConvert.SerializeObject(value);
        }
    }
}
