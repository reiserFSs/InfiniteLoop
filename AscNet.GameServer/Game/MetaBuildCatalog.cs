using AscNet.Common.Database;
using AscNet.Common.Util;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.partner;
using AscNet.Table.V2.share.teamrecommend;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Game
{
    internal sealed class MetaResonanceSpec
    {
        public int Type { get; init; }
        public int Id { get; init; }
    }

    internal sealed class MetaBuildPreset
    {
        public string Name { get; init; } = string.Empty;
        public string Source { get; init; } = string.Empty;
        public int WeaponId { get; init; }
        public List<int> WeaponResonanceIds { get; init; } = [];
        public int OverrunSuitId { get; init; }
        public List<int> MemoryIds { get; init; } = [];
        public List<MetaResonanceSpec> TopResonances { get; init; } = [];
        public List<MetaResonanceSpec> BottomResonances { get; init; } = [];
        public bool Hypertune { get; init; } = true;
        public int PartnerTemplateId { get; init; }
        public string Summary { get; init; } = string.Empty;
    }

    internal sealed class MetaBuildCharacterEntry
    {
        public string Name { get; init; } = string.Empty;
        public string WikiPage { get; init; } = string.Empty;
        public Dictionary<string, MetaBuildPreset> Presets { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }

    internal static class MetaBuildCatalog
    {
        private const string CatalogPath = "Configs/meta_builds.json";
        private static readonly AscNet.Logging.Logger Log = new(typeof(MetaBuildCatalog), AscNet.Logging.LogLevel.DEBUG, AscNet.Logging.LogLevel.DEBUG);

        public static readonly string[] PresetTags =
        [
            "endgame",
            "ppc",
            "wz",
            "support",
            "affix",
            "highdiff"
        ];

        private static readonly Lazy<Dictionary<uint, MetaBuildCharacterEntry>> Entries = new(LoadCatalog);

        private static Dictionary<uint, MetaBuildCharacterEntry> LoadCatalog()
        {
            Dictionary<uint, MetaBuildCharacterEntry> result = new();
            JObject root;
            try
            {
                root = JsonSnapshot.LoadObject(CatalogPath);
            }
            catch (Exception ex)
            {
                Log.Warn($"Failed to load {CatalogPath}: {ex.Message}");
                return result;
            }

            if (root["characters"] is not JObject chars)
                return result;

            foreach ((string key, JToken? token) in chars)
            {
                if (!uint.TryParse(key, out uint charId) || token is not JObject obj)
                    continue;

                MetaBuildCharacterEntry entry = new()
                {
                    Name = obj.Value<string>("name") ?? string.Empty,
                    WikiPage = obj.Value<string>("wikiPage") ?? string.Empty
                };

                if (obj["presets"] is JObject presetsObj)
                {
                    foreach ((string tag, JToken? presetToken) in presetsObj)
                    {
                        if (presetToken is not JObject pObj)
                            continue;
                        MetaBuildPreset? preset = pObj.ToObject<MetaBuildPreset>();
                        if (preset is not null)
                            entry.Presets[tag.ToLowerInvariant()] = preset;
                    }
                }

                if (entry.Presets.Count > 0)
                    result[charId] = entry;
            }

            return result;
        }

        public static bool IsValidPresetTag(string tag) =>
            PresetTags.Contains(tag, StringComparer.OrdinalIgnoreCase);

        public static IReadOnlyList<(string Tag, MetaBuildPreset Preset)> GetAvailablePresets(uint characterId)
        {
            if (Entries.Value.TryGetValue(characterId, out MetaBuildCharacterEntry? entry))
            {
                List<(string, MetaBuildPreset)> list = [];
                foreach (string tag in PresetTags)
                {
                    if (entry.Presets.TryGetValue(tag, out MetaBuildPreset? preset))
                        list.Add((tag, preset));
                }
                return list;
            }

            MetaBuildPreset? fallback = BuildTeamRecommendFallback(characterId);
            return fallback is null ? [] : [("endgame", fallback)];
        }

        public static bool TryGetBuild(uint characterId, string requestedPreset, out MetaBuildPreset build, out string resolvedPreset)
        {
            string normalized = string.IsNullOrWhiteSpace(requestedPreset)
                ? "endgame"
                : requestedPreset.Trim().ToLowerInvariant();

            if (Entries.Value.TryGetValue(characterId, out MetaBuildCharacterEntry? entry))
            {
                if (entry.Presets.TryGetValue(normalized, out MetaBuildPreset? exact))
                {
                    build = exact;
                    resolvedPreset = normalized;
                    return true;
                }
                if (entry.Presets.TryGetValue("endgame", out MetaBuildPreset? endgame))
                {
                    build = endgame;
                    resolvedPreset = "endgame";
                    return true;
                }
                KeyValuePair<string, MetaBuildPreset> first = entry.Presets.First();
                build = first.Value;
                resolvedPreset = first.Key;
                return true;
            }

            MetaBuildPreset? fallback = BuildTeamRecommendFallback(characterId);
            if (fallback is not null)
            {
                build = fallback;
                resolvedPreset = "endgame";
                return true;
            }

            build = null!;
            resolvedPreset = string.Empty;
            return false;
        }

        private static MetaBuildPreset? BuildTeamRecommendFallback(uint characterId)
        {
            TeamRecommendBaseCharacterTable? rec = TableReaderV2.Parse<TeamRecommendBaseCharacterTable>()
                .Where(row => row.CharacterId == characterId)
                .OrderByDescending(row => row.CharacterQualityStar)
                .ThenByDescending(row => row.Id)
                .FirstOrDefault();
            if (rec is null)
                return null;

            List<int> mems = rec.EquipIds.Take(6).ToList();
            while (mems.Count < 6)
                mems.Add(0);

            int partnerId = rec.PartnerId;
            if (partnerId <= 0)
            {
                partnerId = TableReaderV2.Parse<PartnerTable>()
                    .Where(row => row.RecommendCharacterId == characterId)
                    .Select(row => row.Id)
                    .DefaultIfEmpty(0)
                    .Max();
            }

            HashSet<int> awakeSet = TableReaderV2.Parse<EquipAwakeTable>().Select(a => a.Id).ToHashSet();
            List<int> wres = rec.WeaponResonanceSkillIds.Where(id => id > 0).ToList();
            return new MetaBuildPreset
            {
                Name = $"TeamRecommend {rec.Id}",
                Source = "teamrecommend",
                WeaponId = rec.WeaponId,
                WeaponResonanceIds = wres,
                OverrunSuitId = rec.WeaponOverrunChoseSuit,
                MemoryIds = mems,
                Hypertune = mems.Any(id => id > 0 && awakeSet.Contains(id)),
                PartnerTemplateId = partnerId,
                Summary = $"TeamRecommendBaseCharacter {rec.Id}"
            };
        }
    }
}
