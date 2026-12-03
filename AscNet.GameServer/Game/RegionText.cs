using AscNet.Common.Util;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AscNet.GameServer.Game;

/// <summary>
/// Texts the server itself sends (shop and package names) come from EN-only snapshots. A region's replacements live in
/// Resources/regions/&lt;region&gt;/Configs/&lt;file&gt;; EN, a region without the file and an id missing from it keep the snapshot text.
/// </summary>
internal static class RegionText
{
    private static readonly ConcurrentDictionary<(string Region, string File), JObject> Overlays = new();

    public static JObject Overlay(string? region, string file) =>
        string.IsNullOrEmpty(region) || region == ClientRegions.Default || !ClientRegions.GateRegions.Contains(region)
            ? new JObject()
            : Overlays.GetOrAdd((region, file), key =>
                JsonSnapshot.LoadObject(Path.Combine("regions", key.Region, "Configs", key.File)));
}
