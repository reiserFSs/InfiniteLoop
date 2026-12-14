using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace AscNet.Common.Util;

/// <summary>
/// Which regional client a login belongs to. The shared tables are EN-derived, but a TW/KR/JP/CN client resolves ids against
/// its own tables, so the server must know the region to send only ids that client has (<see cref="TableReaderV2.Parse{T}(string?)"/>).
/// The TCP login carries no package: the gate request is the only link between the SDK package and the player. Each regional
/// package's <c>ServerListStr</c> points at <c>/api/Login/Login-&lt;region&gt;</c> (EN: plain <c>/api/Login/Login</c>); the gate
/// remembers the region by the player's game token, and the TCP LoginRequest persists it on the player (a reconnect after a
/// server restart has no gate request).
/// </summary>
public static class ClientRegions
{
    public const string Default = "en";
    public static readonly string[] GateRegions = ["tw", "kr", "jp", "cn"];
    public static IEnumerable<string> AndroidGateRegions => GateRegions.Prepend(Default);
    private const int MaxTrackedTokens = 16_384;
    private static readonly ConcurrentDictionary<string, (string Region, bool IsAndroid)> byPlayerToken = new();
    private static readonly ConcurrentDictionary<string, long> byPlayerTokenTouched = new();

    public static void Remember(string playerToken, string region, bool isAndroid = false)
    {
        if (byPlayerToken.Count >= MaxTrackedTokens && !byPlayerToken.ContainsKey(playerToken))
        {
            long cutoff = Environment.TickCount64 - 30 * 60 * 1000L;
            foreach (KeyValuePair<string, long> entry in byPlayerTokenTouched)
            {
                if (entry.Value < cutoff)
                {
                    byPlayerToken.TryRemove(entry.Key, out _);
                    byPlayerTokenTouched.TryRemove(entry.Key, out _);
                }
            }
            if (byPlayerToken.Count >= MaxTrackedTokens)
            {
                byPlayerToken.Clear();
                byPlayerTokenTouched.Clear();
            }
        }
        byPlayerToken[playerToken] = (region, isAndroid);
        byPlayerTokenTouched[playerToken] = Environment.TickCount64;
    }

    public static string? Recall(string playerToken) => byPlayerToken.TryGetValue(playerToken, out var profile) ? profile.Region : null;
    public static bool IsAndroid(string playerToken) => byPlayerToken.TryGetValue(playerToken, out var profile) && profile.IsAndroid;
    public static bool TryIsAndroid(string playerToken, out bool isAndroid)
    {
        if (byPlayerToken.TryGetValue(playerToken, out var profile))
        {
            isAndroid = profile.IsAndroid;
            return true;
        }
        isAndroid = false;
        return false;
    }
    public static bool IsAndroidGatePath(string? path) => AndroidRegionFromGate(path) is not null;
    public static string? AndroidRegionFromPackage(string? package) => RegionOfPackage(package);

    /// <summary>The region of an SDK package id; null for EN (and unknown packages, which keep the shared EN tables).</summary>
    public static string? FromPackage(string? package)
    {
        string? region = RegionOfPackage(package);
        return region == Default ? null : region;
    }

    // The region is the id's suffix, not a fixed list: store builds of one region differ only in the prefix (Google Play adds
    // ".gplay.", JP's uses the herogame publisher). Keep identical to Android/relay.py and launcher ClientPackages.java.
    private static readonly Regex PackagePattern = new(
        @"\Acom\.(?:kurogame|herogame)\.(?:gplay\.)?(?:punishing\.grayraven\.(?<region>en|jp|tw|kr)|haru\.(?:kuro|hero))\z",
        RegexOptions.CultureInvariant);

    private static string? RegionOfPackage(string? package)
    {
        if (package is null) return null;
        Match match = PackagePattern.Match(package);
        if (!match.Success) return null;
        return match.Groups["region"].Success ? match.Groups["region"].Value : "cn";
    }

    /// <summary>The gate path's region: <c>/api/Login/Login-tw</c> is "tw", plain <c>/api/Login/Login</c> is EN.</summary>
    public static string FromGatePath(string? path)
    {
        string? suffix = path?.TrimEnd('/');
        string? androidRegion = AndroidRegionFromGate(suffix);
        if (androidRegion is not null) return androidRegion;
        return suffix is not null && suffix.StartsWith(GatePrefix, StringComparison.Ordinal) && GateRegions.Contains(suffix[GatePrefix.Length..])
            ? suffix[GatePrefix.Length..] : Default;
    }

    private static string? AndroidRegionFromGate(string? path)
    {
        const string platformSuffix = "-android";
        string? route = path?.TrimEnd('/');
        if (route is null || route.Length <= GatePrefix.Length + platformSuffix.Length
            || !route.StartsWith(GatePrefix, StringComparison.OrdinalIgnoreCase)
            || !route.EndsWith(platformSuffix, StringComparison.OrdinalIgnoreCase))
            return null;
        string region = route[GatePrefix.Length..^platformSuffix.Length].ToLowerInvariant();
        return AndroidGateRegions.Contains(region) ? region : null;
    }

    private const string GatePrefix = "/api/Login/Login-";
}
