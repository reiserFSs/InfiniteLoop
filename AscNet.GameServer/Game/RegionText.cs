using AscNet.Common.Util;
using AscNet.Logging;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AscNet.GameServer.Game;

/// <summary>
/// Texts the server itself sends (shop and package names) come from EN-only snapshots. A region's replacements live in
/// Resources/regions/&lt;region&gt;/Configs/&lt;file&gt;; EN, a region without the file and an id missing from it keep the snapshot text.
/// </summary>
internal static class RegionText
{
    private static readonly JObject Empty = new();
    private static readonly ConcurrentDictionary<(string Region, string File), JObject> Overlays = new();
    private static readonly Logger log = new(typeof(RegionText), LogLevel.DEBUG, LogLevel.DEBUG);

    public static JObject Overlay(string? region, string file) =>
        string.IsNullOrEmpty(region) || region == ClientRegions.Default || !ClientRegions.GateRegions.Contains(region)
            ? Empty
            : Overlays.GetOrAdd((region, file), Load);

    // A broken overlay must not break the request that reads it: log once and keep the snapshot (EN) text.
    private static JObject Load((string Region, string File) key)
    {
        try { return JsonSnapshot.LoadObject(Path.Combine("regions", key.Region, "Configs", key.File)); }
        catch (Exception error) when (error is Newtonsoft.Json.JsonException or IOException)
        {
            log.Error($"Ignoring region text {key.Region}/{key.File}: {error.Message}");
            return new JObject();
        }
    }
}
