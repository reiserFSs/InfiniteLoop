using System.Collections.Concurrent;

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
    private static readonly ConcurrentDictionary<string, (string Region, bool IsAndroid)> byPlayerToken = new();

    public static void Remember(string playerToken, string region, bool isAndroid = false) =>
        byPlayerToken[playerToken] = (region, isAndroid);

    public static string? Recall(string playerToken) => byPlayerToken.TryGetValue(playerToken, out var profile) ? profile.Region : null;
    public static bool IsAndroid(string playerToken) => byPlayerToken.TryGetValue(playerToken, out var profile) && profile.IsAndroid;
    public static bool IsAndroidGatePath(string? path) => AndroidRegionFromGate(path) is not null;
    public static string? AndroidRegionFromPackage(string? package) =>
        package == "com.kurogame.punishing.grayraven.en" ? Default : FromPackage(package);

    /// <summary>The region of an SDK package id; null for EN (and unknown packages, which keep the shared EN tables).</summary>
    public static string? FromPackage(string? package) => package switch
    {
        "com.kurogame.punishing.grayraven.tw" => "tw",
        "com.kurogame.punishing.grayraven.kr" => "kr",
        "com.kurogame.punishing.grayraven.jp" or "com.herogame.gplay.punishing.grayraven.jp" => "jp",
        "com.kurogame.haru.kuro" or "com.kurogame.haru.hero" => "cn",
        _ => null
    };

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
