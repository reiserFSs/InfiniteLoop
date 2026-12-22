using System.Globalization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.Options;
using MongoDB.Driver;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.character.skill;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using Newtonsoft.Json;
using AscNet.Logging;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.character.quality;
using AscNet.Table.V2.share.character.grade;
using AscNet.Table.V2.share.character.enhanceskill;
using AscNet.Table.V2.share.condition;
using AscNet.Table.V2.share.fashion;
using AscNet.Table.V2.share.partner;
using AscNet.Table.V2.share.attrib;
using AscNet.Table.V2.share.exhibition;

namespace AscNet.Common.Database
{
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    public partial class Character
    {
        public static readonly List<CharacterLevelUpTemplate> characterLevelUpTemplates;
        public static readonly List<EquipLevelUpTemplate> equipLevelUpTemplates;
        private static readonly Dictionary<(int Type, int Level), CharacterLevelUpTemplate> characterLevelUpByTypeAndLevel;
        private static readonly Dictionary<int, int> characterMaxLevelByType;
        private static readonly Dictionary<(int TemplateId, int Level), EquipLevelUpTemplate> equipLevelUpByTemplateAndLevel;
        public static IMongoCollection<Character> collection = Common.db.GetCollection<Character>("characters");

        private static IReadOnlyDictionary<int, EquipTable> EquipsById =>
            TableReaderV2.GetOrBuildIndex<EquipTable, int>("Id", row => row.Id);
        private static IReadOnlyDictionary<(int EquipId, int Times), EquipBreakThroughTable> EquipBreakThroughsByEquipAndTimes =>
            TableReaderV2.GetOrBuildIndex<EquipBreakThroughTable, (int, int)>("EquipId_Times", row => (row.EquipId, row.Times));
        private static IReadOnlyDictionary<int, EquipResonanceTable> EquipResonancesById =>
            TableReaderV2.GetOrBuildIndex<EquipResonanceTable, int>("Id", row => row.Id);
        private static IReadOnlyDictionary<int, IReadOnlyList<AttribPoolTable>> AttribPoolsByPoolId =>
            TableReaderV2.GetOrBuildLookup<AttribPoolTable, int>("PoolId", row => row.PoolId);
        private static IReadOnlyDictionary<int, CharacterTable> CharactersById =>
            TableReaderV2.GetOrBuildIndex<CharacterTable, int>("Id", row => row.Id);
        private static IReadOnlyDictionary<int, CharacterSkillTable> CharacterSkillsByCharacterId =>
            TableReaderV2.GetOrBuildIndex<CharacterSkillTable, int>("CharacterId", row => row.CharacterId);
        private static IReadOnlyDictionary<int, CharacterSkillGroupTable> CharacterSkillGroupsById =>
            TableReaderV2.GetOrBuildIndex<CharacterSkillGroupTable, int>("Id", row => row.Id);
        private static IReadOnlyDictionary<int, IReadOnlyList<CharacterQualityTable>> CharacterQualitiesByCharacterId =>
            TableReaderV2.GetOrBuildLookup<CharacterQualityTable, int>("CharacterId", row => row.CharacterId);
        private static IReadOnlyDictionary<int, CharacterQualityFragmentTable> CharacterQualityFragmentsByQuality =>
            TableReaderV2.GetOrBuildIndex<CharacterQualityFragmentTable, int>("Quality", row => row.Quality);
        private static IReadOnlyDictionary<int, IReadOnlyList<CharacterSkillUpgradeTable>> CharacterSkillUpgradesBySkillId =>
            TableReaderV2.GetOrBuildLookup<CharacterSkillUpgradeTable, int>("SkillId", row => row.SkillId);
        private static IReadOnlyDictionary<(int SkillId, int Level), CharacterSkillUpgradeTable> CharacterSkillUpgradesBySkillAndLevel =>
            TableReaderV2.GetOrBuildIndex<CharacterSkillUpgradeTable, (int, int)>("SkillId_Level", row => (row.SkillId, row.Level));
        private static IReadOnlyDictionary<int, IReadOnlyList<CharacterSkillLevelEffectTable>> CharacterSkillLevelEffectsBySkillId =>
            TableReaderV2.GetOrBuildLookup<CharacterSkillLevelEffectTable, int>("SkillId", row => row.SkillId);
        private static IReadOnlyDictionary<int, ConditionTable> ConditionsById =>
            TableReaderV2.GetOrBuildIndex<ConditionTable, int>("Id", row => row.Id);
        private static IReadOnlyDictionary<int, IReadOnlyList<ExhibitionRewardTable>> ExhibitionRewardsByCharacterId =>
            TableReaderV2.GetOrBuildLookup<ExhibitionRewardTable, int>("CharacterId", row => row.CharacterId);
        private static IReadOnlyDictionary<int, IReadOnlyList<ExhibitionLimitTable>> ExhibitionLimitsByCharacterId =>
            TableReaderV2.GetOrBuildLookup<ExhibitionLimitTable, int>("CharacterId", row => row.CharacterId);
        private static IReadOnlyDictionary<string, AscNet.Table.V2.share.config.ConfigTable> ConfigsByKey =>
            TableReaderV2.GetOrBuildIndex<AscNet.Table.V2.share.config.ConfigTable, string>("Key", row => row.Key);
        private static IReadOnlyDictionary<int, FashionTable> FashionsById =>
            TableReaderV2.GetOrBuildIndex<FashionTable, int>("Id", row => row.Id);
        private static IReadOnlyDictionary<int, PartnerTable> PartnersById =>
            TableReaderV2.GetOrBuildIndex<PartnerTable, int>("Id", row => row.Id);
        private static IReadOnlyDictionary<int, PartnerSkillTable> PartnerSkillsByPartnerId =>
            TableReaderV2.GetOrBuildIndex<PartnerSkillTable, int>("PartnerId", row => row.PartnerId);
        private static IReadOnlyDictionary<int, PartnerMainSkillGroupTable> PartnerMainSkillGroupsById =>
            TableReaderV2.GetOrBuildIndex<PartnerMainSkillGroupTable, int>("Id", row => row.Id);
        private static IReadOnlyDictionary<int, IReadOnlyList<PartnerSkillEffectTable>> PartnerSkillEffectsBySkillId =>
            TableReaderV2.GetOrBuildLookup<PartnerSkillEffectTable, int>("SkillId", row => row.SkillId);
        private static IReadOnlyDictionary<int, EnhanceSkillTable> EnhanceSkillsByCharacterId =>
            TableReaderV2.GetOrBuildIndex<EnhanceSkillTable, int>("CharacterId", row => row.CharacterId);
        private static IReadOnlyDictionary<int, EnhanceSkillGroupTable> EnhanceSkillGroupsById =>
            TableReaderV2.GetOrBuildIndex<EnhanceSkillGroupTable, int>("Id", row => row.Id);
        private static IReadOnlyDictionary<int, IReadOnlyList<EnhanceSkillUpgradeTable>> EnhanceSkillUpgradesBySkillId =>
            TableReaderV2.GetOrBuildLookup<EnhanceSkillUpgradeTable, int>("SkillId", row => row.SkillId);

        private static readonly Lazy<HashSet<int>> ownableCharacterIds = new(() =>
        {
            HashSet<int> ids = TableReaderV2.Parse<CharacterTable>()
                .Select(row => row.Id)
                .ToHashSet();
            ids.IntersectWith(TableReaderV2.Parse<CharacterSkillTable>()
                .Select(row => row.CharacterId));
            ids.IntersectWith(TableReaderV2.Parse<CharacterQualityTable>()
                .Select(row => row.CharacterId));
            ids.IntersectWith(TableReaderV2.Parse<CharacterGradeTable>()
                .Where(row => row.Grade == 1)
                .Select(row => row.CharacterId));
            return ids;
        });

        static Character()
        {
            string characterLevelUpTemplatePath = JsonSnapshot.ResolvePath("Data/CharacterLevelUpTemplate.json");
            characterLevelUpTemplates = File.Exists(characterLevelUpTemplatePath)
                ? JsonConvert.DeserializeObject<List<CharacterLevelUpTemplate>>(File.ReadAllText(characterLevelUpTemplatePath)) ?? new()
                : new();

            characterLevelUpByTypeAndLevel = new(characterLevelUpTemplates.Count);
            characterMaxLevelByType = new();
            foreach (CharacterLevelUpTemplate row in characterLevelUpTemplates)
            {
                characterLevelUpByTypeAndLevel.TryAdd((row.Type, row.Level), row);
                if (!characterMaxLevelByType.TryGetValue(row.Type, out int maxLevel) || row.Level > maxLevel)
                    characterMaxLevelByType[row.Type] = row.Level;
            }

            string equipLevelUpTemplatePath = JsonSnapshot.ResolvePath("Data/EquipLevelUpTemplate.json");
            equipLevelUpTemplates = File.Exists(equipLevelUpTemplatePath)
                ? JsonConvert.DeserializeObject<List<EquipLevelUpTemplate>>(File.ReadAllText(equipLevelUpTemplatePath)) ?? new()
                : new();

            equipLevelUpByTemplateAndLevel = new(equipLevelUpTemplates.Count);
            foreach (EquipLevelUpTemplate row in equipLevelUpTemplates)
                equipLevelUpByTemplateAndLevel.TryAdd((row.TemplateId, row.Level), row);
        }

        private uint NextEquipId => Equips.MaxBy(x => x.Id)?.Id + 1 ?? 1;

        public static Character FromUid(long uid, IReadOnlyCollection<int> gatherRewards)
        {
            Character character = collection.Find(Builders<Character>.Filter.Eq(x => x.Uid, uid)).FirstOrDefault() ?? Create(uid);
            bool changed = false;
            if (character.NormalizeEquipsForCurrentTables())
                changed = true;
            if (character.NormalizeCharactersForCurrentTables(gatherRewards))
                changed = true;
            if (character.NormalizeWeaponFashionsForCurrentTables())
                changed = true;
            if (changed)
                character.Save();

            return character;
        }

        public static int GetLiberateLevel(uint characterId, IReadOnlyCollection<int> gatherRewards)
        {
            if (characterId > int.MaxValue
                || !ExhibitionRewardsByCharacterId.TryGetValue((int)characterId, out IReadOnlyList<ExhibitionRewardTable>? rewards))
            {
                return 0;
            }

            int maxLevel = 0;
            foreach (ExhibitionRewardTable reward in rewards)
            {
                if (gatherRewards.Contains(reward.Id) && reward.LevelId > maxLevel)
                    maxLevel = reward.LevelId;
            }
            return maxLevel;
        }

        // XCharacterAgency.CheckHasSuperExhibitionBallColor reads CharacterData.MagicList against
        // Config HigherLiberateLvMagicId; an unset super-liberated ball character shows (and fights with)
        // the first colour. Retail captures: every LiberateLv 5 SetBallColor character carries one entry,
        // LiberateLv 3 carries none.
        public static bool EnsureLiberateBallMagic(CharacterData character)
        {
            const int superLiberateLevel = 5; // XEnumConst.CHARACTER.GrowUpLevel.Super
            if (character.LiberateLv < superLiberateLevel || character.MagicList.Count > 0
                || character.Id > int.MaxValue
                || !ExhibitionLimitsByCharacterId.TryGetValue((int)character.Id, out IReadOnlyList<ExhibitionLimitTable>? limits)
                || !limits.Any(row => row.SetBallColor > 0))
                return false;
            string balls = ConfigsByKey["HigherLiberateLvMagicId"].Value;
            character.MagicList = [new CharacterSkill { Id = uint.Parse(balls.Split('|')[0]), Level = 1 }];
            return true;
        }


        public static bool IsOwnableEquipTemplate(EquipTable equip)
        {
            return equip.Priority != 100;
        }

        public static EquipTable? ResolveEquipTemplate(uint templateId)
        {
            if (templateId > int.MaxValue)
                return null;
            return EquipsById.TryGetValue((int)templateId, out EquipTable? exact) && IsOwnableEquipTemplate(exact)
                ? exact
                : null;
        }

        public static EquipBreakThroughTable? ResolveEquipBreakThrough(uint templateId, int breakthrough)
        {
            if (ResolveEquipTemplate(templateId) is null)
                return null;

            return EquipBreakThroughsByEquipAndTimes.GetValueOrDefault(((int)templateId, breakthrough));
        }

        private bool RepairUnambiguousEquippedAttributeResonanceBindings(
            EquipData equip,
            EquipTable? equipTable,
            HashSet<uint>? ownedCharacterIds = null)
        {
            if ((equip.ResonanceInfo is null || equip.ResonanceInfo.Count == 0)
                && (equip.UnconfirmedResonanceInfo is null || equip.UnconfirmedResonanceInfo.Count == 0))
            {
                return false;
            }

            bool ownsCarrier = equip.CharacterId > 0 && (ownedCharacterIds is not null
                ? ownedCharacterIds.Contains((uint)equip.CharacterId)
                : Characters.Any(character => character.Id == equip.CharacterId));
            if (equipTable is null || equipTable.Site <= 0 || !ownsCarrier || equip.TemplateId > int.MaxValue)
            {
                return false;
            }

            if (!EquipResonancesById.TryGetValue((int)equip.TemplateId, out EquipResonanceTable? resonanceTable))
                return false;

            bool changed = false;
            IReadOnlyDictionary<int, IReadOnlyList<AttribPoolTable>> attribPools = AttribPoolsByPoolId;
            foreach (ResonanceInfo resonance in (equip.ResonanceInfo ?? [])
                         .Concat(equip.UnconfirmedResonanceInfo ?? [])
                         .Where(value => value.Type == EquipResonanceType.Attrib
                             && value.CharacterId == 0 && value.Slot > 0))
            {
                int poolId = resonanceTable.AttribPoolId.ElementAtOrDefault(resonance.Slot - 1);
                if (poolId <= 0 || !attribPools.TryGetValue(poolId, out IReadOnlyList<AttribPoolTable>? poolRows))
                    continue;

                bool valid = false;
                foreach (AttribPoolTable row in poolRows)
                {
                    if (row.Id == resonance.TemplateId)
                    {
                        valid = true;
                        break;
                    }
                }
                if (!valid)
                    continue;

                resonance.CharacterId = equip.CharacterId;
                LoggerFactory.Logger?.Info(
                    $"Repairing equipped attribute resonance binding equipId={equip.Id} " +
                    $"templateId={equip.TemplateId} slot={resonance.Slot} characterId={equip.CharacterId} " +
                    $"resonanceTemplateId={resonance.TemplateId}");
                changed = true;
            }

            return changed;
        }

        public static bool NormalizeEquipResonances(EquipData equip)
        {
            EquipTable? equipTable = equip.TemplateId <= int.MaxValue
                ? EquipsById.GetValueOrDefault((int)equip.TemplateId)
                : null;
            return NormalizeEquipResonances(equip, equipTable);
        }

        private static bool NormalizeEquipResonances(EquipData equip, EquipTable? equipTable)
        {
            if (equip.ResonanceInfo is { Count: 0 } && equip.UnconfirmedResonanceInfo is { Count: 0 })
                return false;

            foreach (ResonanceInfo dropped in (equip.ResonanceInfo ?? [])
                         .Concat(equip.UnconfirmedResonanceInfo ?? [])
                         .Where(resonance => !IsValidResonance(resonance, equipTable)))
            {
                LoggerFactory.Logger?.Warn(
                    $"Dropping invalid equip resonance equipId={equip.Id} templateId={equip.TemplateId} " +
                    $"slot={dropped.Slot} type={(int)dropped.Type} characterId={dropped.CharacterId} " +
                    $"resonanceTemplateId={dropped.TemplateId} useItemId={dropped.UseItemId}");
            }
            List<ResonanceInfo> active = NormalizeResonanceList(equip.ResonanceInfo, equipTable);
            List<ResonanceInfo> pending = NormalizeResonanceList(equip.UnconfirmedResonanceInfo, equipTable);
            HashSet<int> activeSlots = active.Select(resonance => resonance.Slot).ToHashSet();
            List<ResonanceInfo> remainingPending = [];
            foreach (ResonanceInfo resonance in pending)
            {
                if (!activeSlots.Contains(resonance.Slot))
                {
                    active.Add(resonance);
                    activeSlots.Add(resonance.Slot);
                }
                else
                {
                    remainingPending.Add(resonance);
                }
            }
            bool changed = equip.ResonanceInfo is null
                || equip.UnconfirmedResonanceInfo is null
                || !equip.ResonanceInfo.SequenceEqual(active)
                || !equip.UnconfirmedResonanceInfo.SequenceEqual(remainingPending);
            equip.ResonanceInfo = active;
            equip.UnconfirmedResonanceInfo = remainingPending;
            return changed;
        }


        private static List<ResonanceInfo> NormalizeResonanceList(
            IEnumerable<ResonanceInfo>? resonances,
            EquipTable? equipTable)
        {
            return (resonances ?? [])
                .Where(resonance => IsValidResonance(resonance, equipTable))
                .GroupBy(resonance => resonance.Slot)
                .Select(slot => slot.Last())
                .ToList();
        }

        private static bool IsValidResonance(ResonanceInfo resonance, EquipTable? equipTable)
        {
            if (resonance.Slot <= 0 || resonance.TemplateId <= 0)
                return false;
            if (resonance.Type is EquipResonanceType.Attrib or EquipResonanceType.WeaponSkill)
                return true;
            bool isWeapon = equipTable is { Site: 0, WeaponSkillId: > 0 };
            if (isWeapon && resonance.Type == EquipResonanceType.CharacterSkill)
                return false;
            if (resonance.Type != EquipResonanceType.CharacterSkill || resonance.CharacterId <= 0)
                return false;

            if (!CharacterSkillsByCharacterId.TryGetValue(resonance.CharacterId, out CharacterSkillTable? characterSkills))
                return false;

            IReadOnlyDictionary<int, CharacterSkillGroupTable> skillGroupsById = CharacterSkillGroupsById;
            foreach (int groupId in characterSkills.SkillGroupId)
            {
                if (skillGroupsById.TryGetValue(groupId, out CharacterSkillGroupTable? group)
                    && group.SkillId.Contains(resonance.TemplateId))
                    return true;
            }
            return false;
        }

        public bool NormalizeEquipsForCurrentTables()
        {
            if (Equips is null)
            {
                Equips = new();
                return true;
            }

            IReadOnlyDictionary<int, EquipTable> equipRowsById = EquipsById;
            IReadOnlyDictionary<(int EquipId, int Times), EquipBreakThroughTable> breakThroughsByEquipAndTimes =
                EquipBreakThroughsByEquipAndTimes;
            HashSet<uint> ownedCharacterIds = (Characters ?? []).Select(character => character.Id).ToHashSet();
            List<EquipData> normalizedEquips = new();
            HashSet<uint> usedIds = new();
            uint nextId = 1;
            bool changed = false;

            foreach (EquipData equip in Equips)
            {
                // IsRecycle persists only as the client's EquipUpdateRecycleRequest mark on an unworn
                // permanent chip; worn or Type 99 recycled rows are transient grants and are dropped.
                if (equip.TemplateId == 0
                    || equip.TemplateId > int.MaxValue
                    || !equipRowsById.TryGetValue((int)equip.TemplateId, out EquipTable? ownedTemplate)
                    || !IsOwnableEquipTemplate(ownedTemplate)
                    || (equip.IsRecycle && (equip.CharacterId != 0 || ownedTemplate.Type == 99)))
                {
                    changed = true;
                    continue;
                }

                if (equip.Id == 0 || !usedIds.Add(equip.Id))
                {
                    while (usedIds.Contains(nextId))
                        nextId++;

                    equip.Id = nextId;
                    usedIds.Add(equip.Id);
                    changed = true;
                }

                nextId = Math.Max(nextId, equip.Id + 1);

                if (equip.Level <= 0)
                {
                    equip.Level = 1;
                    changed = true;
                }

                if (breakThroughsByEquipAndTimes.TryGetValue(((int)equip.TemplateId, equip.Breakthrough), out EquipBreakThroughTable? progression))
                {
                    int clampedLevel = Math.Clamp(equip.Level, 1, progression.LevelLimit);
                    if (equip.Level != clampedLevel)
                    {
                        equip.Level = clampedLevel;
                        changed = true;
                    }

                    equipLevelUpByTemplateAndLevel.TryGetValue((progression.LevelUpTemplateId, equip.Level), out EquipLevelUpTemplate? levelTemplate);
                    int clampedExp = Math.Clamp(equip.Exp, 0, levelTemplate?.Exp ?? 0);
                    if (equip.Exp != clampedExp)
                    {
                        equip.Exp = clampedExp;
                        changed = true;
                    }
                }

                if (equip.ResonanceInfo is null)
                {
                    equip.ResonanceInfo = new();
                    changed = true;
                }

                if (equip.UnconfirmedResonanceInfo is null)
                {
                    equip.UnconfirmedResonanceInfo = new();
                    changed = true;
                }

                if (RepairUnambiguousEquippedAttributeResonanceBindings(
                        equip, ownedTemplate, ownedCharacterIds))
                {
                    changed = true;
                }

                if (NormalizeEquipResonances(equip, ownedTemplate))
                    changed = true;

                if (equip.AwakeSlotList is null)
                {
                    equip.AwakeSlotList = new();
                    changed = true;
                }
                else if (equip.AwakeSlotList.Count > 0)
                {
                    HashSet<int> activeResonanceSlots = equip.ResonanceInfo
                        .Select(resonance => resonance.Slot)
                        .ToHashSet();
                    List<int> canonicalAwakeSlots = equip.AwakeSlotList
                        .Select(value => Convert.ToInt32((object)value, CultureInfo.InvariantCulture))
                        .Where(slot => activeResonanceSlots.Contains(slot))
                        .Distinct()
                        .Order()
                        .ToList();
                    if (!equip.AwakeSlotList
                        .Select(value => Convert.ToInt32((object)value, CultureInfo.InvariantCulture))
                        .SequenceEqual(canonicalAwakeSlots))
                    {
                        equip.AwakeSlotList = canonicalAwakeSlots.Cast<dynamic>().ToList();
                        changed = true;
                    }
                }

                if (equip.WeaponOverrunData is null)
                {
                    equip.WeaponOverrunData = new();
                    changed = true;
                }

                normalizedEquips.Add(equip);
            }

            if (normalizedEquips.Count != Equips.Count)
                changed = true;

            Equips = normalizedEquips;
            return changed;
        }

        public bool NormalizeCharactersForCurrentTables(IReadOnlyCollection<int> gatherRewards)
        {
            bool changed = false;
            if (Characters is null)
            {
                Characters = new();
                changed = true;
            }

            if (Equips is null)
            {
                Equips = new();
                changed = true;
            }

            if (Fashions is null)
            {
                Fashions = new();
                changed = true;
            }

            if (FashionColors is null)
            {
                FashionColors = new();
                changed = true;
            }

            if (Partners is null)
            {
                Partners = new();
                changed = true;
            }


            IReadOnlyDictionary<int, PartnerTable> partnerRowsById = PartnersById;
            HashSet<uint> ownedCharacterIds = Characters.Select(character => character.Id).ToHashSet();
            HashSet<int> carriedCharacterIds = new();

            foreach (PartnerData partner in Partners)
            {
                if (partner.CharacterId != 0)
                {
                    bool ownsCharacter = partner.CharacterId > 0 && ownedCharacterIds.Contains((uint)partner.CharacterId);
                    bool validTemplate = partnerRowsById.ContainsKey(partner.TemplateId);
                    if (!ownsCharacter || !validTemplate || !carriedCharacterIds.Add(partner.CharacterId))
                    {
                        partner.CharacterId = 0;
                        changed = true;
                    }
                }

                partner.SkillList ??= new();
                PartnerSkillData? activeSkill = partner.SkillList.FirstOrDefault(skill => skill.Type == 1);
                int expectedActiveSkillId = InitialPartnerActiveSkillId(partner.TemplateId);
                if (expectedActiveSkillId > 0 && (activeSkill is null || !IsPartnerActiveSkill(partner.TemplateId, activeSkill.Id)))
                {
                    if (activeSkill is not null)
                        partner.SkillList.Remove(activeSkill);
                    partner.SkillList.Insert(0, new PartnerSkillData
                    {
                        Id = expectedActiveSkillId,
                        Level = 1,
                        IsWear = true,
                        Type = 1
                    });
                    changed = true;
                }
                else if (activeSkill is not null
                    && MaxPartnerSkillLevel(activeSkill.Id) is int maxLevel and > 0
                    && (activeSkill.Level < 1 || activeSkill.Level > maxLevel))
                {
                    activeSkill.Level = 1;
                    changed = true;
                }
                changed |= NormalizePartnerMainSkillForCarrier(partner);
            }

            IReadOnlyDictionary<int, CharacterTable> characterRowsById = CharactersById;
            IReadOnlyDictionary<int, CharacterSkillTable> skillRowsByCharacterId = CharacterSkillsByCharacterId;
            IReadOnlyDictionary<int, IReadOnlyList<CharacterQualityTable>> qualityRowsByCharacterId = CharacterQualitiesByCharacterId;
            IReadOnlyDictionary<int, EquipTable> equipRowsById = EquipsById;
            IReadOnlyDictionary<int, FashionTable> fashionRowsById = FashionsById;
            IReadOnlyDictionary<int, IReadOnlyList<uint>> skillIdsByGroupId = GetCachedSkillIdsByGroupId();

            HashSet<int> seenFashionIds = new(Fashions.Count);
            bool fashionsChanged = false;
            for (int i = 0; i < Fashions.Count; i++)
            {
                FashionList fashion = Fashions[i];
                if (fashion.Id <= 0 || !fashionRowsById.ContainsKey((int)fashion.Id) || !seenFashionIds.Add((int)fashion.Id))
                {
                    fashionsChanged = true;
                    break;
                }
            }
            if (fashionsChanged)
            {
                seenFashionIds.Clear();
                List<FashionList> normalizedFashions = new(Fashions.Count);
                foreach (FashionList fashion in Fashions)
                {
                    if (fashion.Id <= 0 || !fashionRowsById.ContainsKey((int)fashion.Id) || !seenFashionIds.Add((int)fashion.Id))
                    {
                        changed = true;
                        continue;
                    }
                    normalizedFashions.Add(fashion);
                }
                Fashions = normalizedFashions;
            }

            HashSet<int> unlockedFashionIds = new(Fashions.Count);
            for (int i = 0; i < Fashions.Count; i++)
            {
                if (!Fashions[i].IsLock)
                    unlockedFashionIds.Add((int)Fashions[i].Id);
            }
            List<FashionColorTable> fashionColorRows = TableReaderV2.Parse<FashionColorTable>();
            for (int i = 0; i < fashionColorRows.Count; i++)
            {
                FashionColorTable color = fashionColorRows[i];
                if (!unlockedFashionIds.Contains(color.OriginalFashionId)
                    && !unlockedFashionIds.Contains(color.TargetFashionId))
                {
                    continue;
                }

                if (!FashionColors.TryGetValue(color.OriginalFashionId, out List<int>? colors))
                    FashionColors[color.OriginalFashionId] = colors = new();

                if (colors.Contains(color.Id))
                    continue;

                colors.Add(color.Id);
                changed = true;
            }

            // Pre-index worn weapons (Site 0 or unknown template) by CharacterId once to avoid O(C * E) scanning.
            Dictionary<int, List<EquipData>>? wornWeaponsByCharId = null;
            for (int i = 0; i < Equips.Count; i++)
            {
                EquipData equip = Equips[i];
                if (equip.CharacterId <= 0)
                    continue;
                if (!equipRowsById.TryGetValue((int)equip.TemplateId, out EquipTable? slotRow) || slotRow.Site == 0)
                {
                    wornWeaponsByCharId ??= new Dictionary<int, List<EquipData>>(Characters.Count);
                    if (!wornWeaponsByCharId.TryGetValue(equip.CharacterId, out List<EquipData>? list))
                        wornWeaponsByCharId[equip.CharacterId] = list = new List<EquipData>(1);
                    list.Add(equip);
                }
            }

            CharacterSkillTableIndexes skillTableIndexes = SharedSkillTableIndexes;
            foreach (CharacterData character in Characters)
            {
                if (!characterRowsById.TryGetValue((int)character.Id, out CharacterTable? characterRow))
                    continue;

                CharacterQualityTable? firstQualityRow = qualityRowsByCharacterId.TryGetValue((int)character.Id, out IReadOnlyList<CharacterQualityTable>? qualityRows)
                    ? qualityRows.OrderBy(quality => quality.Quality).FirstOrDefault()
                    : null;
                if (firstQualityRow is not null)
                {
                    if (character.InitQuality <= 0)
                    {
                        character.InitQuality = firstQualityRow.Quality;
                        changed = true;
                    }

                    if (character.Quality <= 0)
                    {
                        character.Quality = firstQualityRow.Quality;
                        changed = true;
                    }
                }

                if (character.Level <= 0)
                {
                    character.Level = 1;
                    changed = true;
                }

                if (character.Grade <= 0)
                {
                    character.Grade = 1;
                    changed = true;
                }

                if (character.TrustLv <= 0)
                {
                    character.TrustLv = 1;
                    changed = true;
                }

                if (character.LiberateLv <= 0)
                {
                    character.LiberateLv = 1;
                    changed = true;
                }

                int claimedLiberateLv = GetLiberateLevel(character.Id, gatherRewards);
                if (claimedLiberateLv > character.LiberateLv)
                {
                    character.LiberateLv = claimedLiberateLv;
                    changed = true;
                }

                if (EnsureLiberateBallMagic(character))
                    changed = true;

                if (character.CreateTime <= 0)
                {
                    character.CreateTime = DateTimeOffset.Now.ToUnixTimeSeconds();
                    changed = true;
                }

                if (NormalizeEnhanceSkillsForCharacter(character))
                    changed = true;

                if (skillRowsByCharacterId.TryGetValue((int)character.Id, out CharacterSkillTable? skillRow))
                {
                    List<CharacterSkill> normalizedSkills = NormalizeCharacterSkills(
                        character.SkillList,
                        character,
                        skillRow,
                        skillIdsByGroupId, skillTableIndexes, gatherRewards);
                    if (character.SkillList is null || !character.SkillList.SequenceEqual(normalizedSkills))
                    {
                        character.SkillList = normalizedSkills;
                        changed = true;
                    }
                }

                if (characterRow.DefaultNpcFashtionId > 0 && fashionRowsById.ContainsKey(characterRow.DefaultNpcFashtionId))
                {
                    bool hasCompatibleFashion = character.FashionId > 0
                        && fashionRowsById.TryGetValue((int)character.FashionId, out FashionTable? currentFashion)
                        && currentFashion.CharacterId == characterRow.Id;
                    if (!hasCompatibleFashion)
                    {
                        character.FashionId = (uint)characterRow.DefaultNpcFashtionId;
                        changed = true;
                    }

                    if (character.CharacterHeadInfo is null)
                    {
                        character.CharacterHeadInfo = new CharacterData.CharacterHead();
                        changed = true;
                    }

                    bool hasCompatibleHeadFashion = character.CharacterHeadInfo.HeadFashionId > 0
                        && fashionRowsById.TryGetValue((int)character.CharacterHeadInfo.HeadFashionId, out FashionTable? currentHeadFashion)
                        && currentHeadFashion.CharacterId == characterRow.Id;
                    if (!hasCompatibleHeadFashion)
                    {
                        character.CharacterHeadInfo.HeadFashionId = (uint)characterRow.DefaultNpcFashtionId;
                        changed = true;
                    }

                    if (seenFashionIds.Add(characterRow.DefaultNpcFashtionId))
                    {
                        Fashions.Add(new FashionList
                        {
                            Id = characterRow.DefaultNpcFashtionId,
                            IsLock = false
                        });
                        changed = true;
                    }
                }

                if (characterRow.EquipId > 0
                    && equipRowsById.TryGetValue(characterRow.EquipId, out EquipTable? defaultEquipRow)
                    && IsOwnableEquipTemplate(defaultEquipRow))
                {
                    // Only the weapon slot (Site 0) is repaired; worn Memories (Site 1-6) are never weapon-compatible by Type.
                    List<EquipData>? assignedEquips = null;
                    wornWeaponsByCharId?.TryGetValue(characterRow.Id, out assignedEquips);
                    bool hasCompatibleAssignedEquip = false;
                    if (assignedEquips is not null)
                    {
                        for (int wi = 0; wi < assignedEquips.Count; wi++)
                        {
                            if (equipRowsById.TryGetValue((int)assignedEquips[wi].TemplateId, out EquipTable? assignedEquipRow)
                                && assignedEquipRow.Type == characterRow.EquipType)
                            {
                                hasCompatibleAssignedEquip = true;
                                break;
                            }
                        }
                    }

                    if (!hasCompatibleAssignedEquip)
                    {
                        if (assignedEquips is not null)
                        {
                            foreach (EquipData assignedEquip in assignedEquips)
                            {
                                if (!equipRowsById.TryGetValue((int)assignedEquip.TemplateId, out EquipTable? assignedEquipRow)
                                    || assignedEquipRow.Type != characterRow.EquipType)
                                {
                                    assignedEquip.CharacterId = 0;
                                    changed = true;
                                }
                            }
                        }

                        EquipData? existingDefaultEquip = Equips.FirstOrDefault(equip => equip.TemplateId == (uint)characterRow.EquipId && equip.CharacterId == 0);
                        if (existingDefaultEquip is not null)
                        {
                            existingDefaultEquip.CharacterId = characterRow.Id;
                            changed = true;
                        }
                        else
                        {
                            EquipData? equip = AddEquip((uint)characterRow.EquipId, characterRow.Id);
                            changed |= equip is not null;
                        }
                    }
                }
            }
            return changed;
        }
        public bool NormalizeWeaponFashionsForCurrentTables()
        {
            if (WeaponFashions is null)
            {
                WeaponFashions = new();
                return true;
            }


            bool changed = false;
            HashSet<int> seenIds = new();
            List<WeaponFashionData> normalized = new();
            foreach (WeaponFashionData? fashion in WeaponFashions)
            {
                if (fashion is null || fashion.Id <= 0 || !seenIds.Add(fashion.Id))
                {
                    changed = true;
                    continue;
                }

                List<int> useCharacterList = (fashion.UseCharacterList ?? [])
                    .Distinct()
                    .ToList();
                if (fashion.UseCharacterList is null || !fashion.UseCharacterList.SequenceEqual(useCharacterList))
                {
                    fashion.UseCharacterList = useCharacterList;
                    changed = true;
                }
                normalized.Add(fashion);
            }

            List<WeaponFashionData> ordered = normalized.OrderBy(fashion => fashion.Id).ToList();
            if (!normalized.Select(fashion => fashion.Id).SequenceEqual(ordered.Select(fashion => fashion.Id)))
                changed = true;
            WeaponFashions = ordered;
            return changed;
        }


        private static int InitialPartnerActiveSkillId(int templateId)
        {
            if (!PartnerSkillsByPartnerId.TryGetValue(templateId, out PartnerSkillTable? skillConfig))
                return 0;

            return PartnerMainSkillGroupsById.TryGetValue(skillConfig.DefaultMainSkillGroupId, out PartnerMainSkillGroupTable? group)
                ? group.SkillId.FirstOrDefault()
                : 0;
        }

        private static bool IsPartnerActiveSkill(int templateId, int skillId)
        {
            if (!PartnerSkillsByPartnerId.TryGetValue(templateId, out PartnerSkillTable? skillConfig))
                return false;

            IReadOnlyDictionary<int, PartnerMainSkillGroupTable> mainGroupsById = PartnerMainSkillGroupsById;
            foreach (int groupId in skillConfig.MainSkillGroupId)
            {
                if (mainGroupsById.TryGetValue(groupId, out PartnerMainSkillGroupTable? group)
                    && group.SkillId.Contains(skillId))
                    return true;
            }
            return false;
        }

        private static int MaxPartnerSkillLevel(int skillId)
        {
            if (!PartnerSkillEffectsBySkillId.TryGetValue(skillId, out IReadOnlyList<PartnerSkillEffectTable>? effects))
                return 0;

            int maxLevel = 0;
            foreach (PartnerSkillEffectTable effect in effects)
            {
                if (effect.Level > maxLevel)
                    maxLevel = effect.Level;
            }
            return maxLevel;
        }

        private sealed record SkillGroupIndexCache(List<CharacterSkillGroupTable> Source, Dictionary<int, IReadOnlyList<uint>> ByGroupId);
        private static volatile SkillGroupIndexCache? cachedSkillGroups;

        private static IReadOnlyDictionary<int, IReadOnlyList<uint>> GetCachedSkillIdsByGroupId()
        {
            List<CharacterSkillGroupTable> rows = TableReaderV2.Parse<CharacterSkillGroupTable>();
            SkillGroupIndexCache? current = cachedSkillGroups;
            if (current is not null && ReferenceEquals(current.Source, rows))
                return current.ByGroupId;
            Dictionary<int, IReadOnlyList<uint>> built = BuildCharacterSkillIdsByGroupId(rows);
            cachedSkillGroups = new SkillGroupIndexCache(rows, built);
            return built;
        }

        private static readonly CharacterSkillTableIndexes SharedSkillTableIndexes = new();

        private static List<CharacterSkill> BuildInitialCharacterSkills(CharacterData character, CharacterSkillTable characterSkill)
        {
            return NormalizeCharacterSkills(null, character, characterSkill, GetCachedSkillIdsByGroupId(), SharedSkillTableIndexes, []);
        }

        private static Dictionary<int, IReadOnlyList<uint>> BuildCharacterSkillIdsByGroupId(
            IEnumerable<CharacterSkillGroupTable> skillGroups)
        {
            return skillGroups
                .GroupBy(skillGroup => skillGroup.Id)
                .ToDictionary(
                    group => group.Key,
                    group => (IReadOnlyList<uint>)group
                        .SelectMany(skillGroup => skillGroup.SkillId)
                        .Where(skillId => skillId > 0)
                        .Distinct()
                        .Select(skillId => (uint)skillId)
                        .ToArray());
        }
        private sealed class CharacterSkillTableIndexes
        {
            private sealed record MaxLevelCache(List<CharacterSkillLevelEffectTable> Source, Dictionary<int, int> BySkillId);
            private volatile MaxLevelCache? maxLevelCache;

            public IReadOnlyDictionary<int, IReadOnlyList<CharacterSkillUpgradeTable>> UpgradesBySkillId =>
                CharacterSkillUpgradesBySkillId;

            public IReadOnlyDictionary<int, ConditionTable> ConditionsById =>
                Character.ConditionsById;

            public Dictionary<int, int> MaxLevelBySkillId
            {
                get
                {
                    List<CharacterSkillLevelEffectTable> rows = TableReaderV2.Parse<CharacterSkillLevelEffectTable>();
                    MaxLevelCache? current = maxLevelCache;
                    if (current is not null && ReferenceEquals(current.Source, rows))
                        return current.BySkillId;

                    Dictionary<int, int> levels = new(rows.Count / 8 + 16);
                    for (int i = 0; i < rows.Count; i++)
                    {
                        CharacterSkillLevelEffectTable row = rows[i];
                        if (!levels.TryGetValue(row.SkillId, out int maxLevel) || row.Level > maxLevel)
                            levels[row.SkillId] = row.Level;
                    }
                    maxLevelCache = new MaxLevelCache(rows, levels);
                    return levels;
                }
            }
        }


        private static List<CharacterSkill> NormalizeCharacterSkills(
            IReadOnlyList<CharacterSkill>? existingSkills,
            CharacterData character,
            CharacterSkillTable characterSkill,
            IReadOnlyDictionary<int, IReadOnlyList<uint>> skillIdsByGroupId,
            CharacterSkillTableIndexes tableIndexes,
            IReadOnlyCollection<int> gatherRewards)
        {
            List<CharacterSkill> normalizedSkills = new();
            IReadOnlyDictionary<int, IReadOnlyList<CharacterSkillUpgradeTable>> upgradesBySkillId = tableIndexes.UpgradesBySkillId;
            foreach (int skillGroupId in characterSkill.SkillGroupId.Where(skillGroupId => skillGroupId > 0).Distinct())
            {
                if (!skillIdsByGroupId.TryGetValue(skillGroupId, out IReadOnlyList<uint>? groupSkillIds))
                    continue;
                uint defaultSkillId = groupSkillIds.FirstOrDefault();
                CharacterSkillUpgradeTable? initial = defaultSkillId > 0
                    && upgradesBySkillId.TryGetValue((int)defaultSkillId, out IReadOnlyList<CharacterSkillUpgradeTable>? defaultUpgrades)
                        ? defaultUpgrades.FirstOrDefault(row => row.Level == 0)
                        : null;
                if (initial is not null && !MeetsCharacterSkillCondition(character, initial.ConditionId, gatherRewards, tableIndexes))
                    continue;

                CharacterSkill? selectedSkill = existingSkills?.LastOrDefault(skill => groupSkillIds.Contains(skill.Id));
                // Liberation eligibility permits a request; login must not perform that manual unlock.
                if (selectedSkill is null && initial?.ConditionId.Any(id =>
                    tableIndexes.ConditionsById.TryGetValue(id, out ConditionTable? condition) && condition.Type == 11102) == true)
                    continue;
                if (selectedSkill is not null)
                {
                    int maxLevel = tableIndexes.MaxLevelBySkillId.GetValueOrDefault((int)selectedSkill.Id);
                    if (maxLevel > 0 && selectedSkill.Level > maxLevel)
                        normalizedSkills.Add(new CharacterSkill { Id = selectedSkill.Id, Level = maxLevel });
                    else
                        normalizedSkills.Add(selectedSkill);
                }
                else if (defaultSkillId > 0)
                {
                    normalizedSkills.Add(new CharacterSkill { Id = defaultSkillId, Level = 1 });
                }
            }
            ReconcileQualityGatedSkills(character, normalizedSkills, characterSkill, skillIdsByGroupId, tableIndexes, gatherRewards);
            return normalizedSkills;
        }

        private static bool ReconcileQualityGatedSkills(
            CharacterData character,
            List<CharacterSkill> skills,
            CharacterSkillTable characterSkill,
            IReadOnlyDictionary<int, IReadOnlyList<uint>> skillIdsByGroupId,
            CharacterSkillTableIndexes tableIndexes,
            IReadOnlyCollection<int> gatherRewards)
        {
            bool changed = false;
            IReadOnlyDictionary<int, IReadOnlyList<CharacterSkillUpgradeTable>> upgradesBySkillId = tableIndexes.UpgradesBySkillId;
            foreach (int groupId in characterSkill.SkillGroupId.Where(id => id > 0).Distinct())
            {
                if (!skillIdsByGroupId.TryGetValue(groupId, out IReadOnlyList<uint>? groupSkillIds))
                    continue;
                uint skillId = groupSkillIds.FirstOrDefault();
                if (skillId == 0 || !upgradesBySkillId.TryGetValue((int)skillId, out IReadOnlyList<CharacterSkillUpgradeTable>? upgrades)
                    || !upgrades.Any(upgrade => upgrade.ConditionId.Any(id =>
                        tableIndexes.ConditionsById.TryGetValue(id, out ConditionTable? condition) && condition.Type == 13105)))
                    continue;

                int targetLevel = 0;
                for (int level = 0; ; level++)
                {
                    CharacterSkillUpgradeTable? upgrade = upgrades.FirstOrDefault(row => row.Level == level);
                    if (upgrade is null || !MeetsCharacterSkillCondition(character, upgrade.ConditionId, gatherRewards, tableIndexes))
                        break;
                    targetLevel = level + 1;
                }
                int maxLevel = tableIndexes.MaxLevelBySkillId.GetValueOrDefault((int)skillId);
                if (maxLevel > 0)
                    targetLevel = Math.Min(targetLevel, maxLevel);
                CharacterSkill? current = skills.FirstOrDefault(skill => groupSkillIds.Contains(skill.Id));
                if (current is null)
                {
                    if (targetLevel > 0)
                    {
                        skills.Add(new CharacterSkill { Id = skillId, Level = targetLevel });
                        changed = true;
                    }
                }
                else if (targetLevel > current.Level)
                {
                    int currentIndex = skills.IndexOf(current);
                    skills[currentIndex] = new CharacterSkill { Id = current.Id, Level = targetLevel };
                    changed = true;
                }
            }
            return changed;
        }

        public bool UnlockQualityGatedSkills(CharacterData character, IReadOnlyCollection<int> gatherRewards)
        {
            if (character.Id > int.MaxValue
                || !CharacterSkillsByCharacterId.TryGetValue((int)character.Id, out CharacterSkillTable? skillTable))
                return false;
            return ReconcileQualityGatedSkills(character, character.SkillList, skillTable, GetCachedSkillIdsByGroupId(), SharedSkillTableIndexes, gatherRewards);
        }


        public bool TrySwitchCharacterSkill(int skillId, out bool changed)
        {
            changed = false;
            if (skillId <= 0 || Characters is null)
                return false;

            List<CharacterSkillGroupTable> skillGroupRows = TableReaderV2.Parse<CharacterSkillGroupTable>();
            Dictionary<int, IReadOnlyList<uint>> skillIdsByGroupId = BuildCharacterSkillIdsByGroupId(skillGroupRows);
            List<int> matchingGroupIds = skillIdsByGroupId
                .Where(group => group.Value.Contains((uint)skillId))
                .Select(group => group.Key)
                .ToList();
            if (matchingGroupIds.Count == 0)
                return false;

            Dictionary<int, CharacterData> ownedCharactersById = Characters
                .GroupBy(character => (int)character.Id)
                .ToDictionary(group => group.Key, group => group.First());
            List<(CharacterData Character, IReadOnlyList<uint> GroupSkillIds)> ownedMatches =
                TableReaderV2.Parse<CharacterSkillTable>()
                    .Where(skillRow => ownedCharactersById.ContainsKey(skillRow.CharacterId))
                    .SelectMany(skillRow => skillRow.SkillGroupId
                        .Where(matchingGroupIds.Contains)
                        .Distinct()
                        .Select(groupId => (
                            ownedCharactersById[skillRow.CharacterId],
                            skillIdsByGroupId[groupId])))
                    .ToList();
            if (ownedMatches.Count != 1)
                return false;

            (CharacterData character, IReadOnlyList<uint> groupSkillIds) = ownedMatches[0];
            if (groupSkillIds.Count <= 1)
                return false;

            if (character.SkillList is not { } skills)
                return false;

            CharacterSkill? selectedSkill = skills
                .LastOrDefault(skill => groupSkillIds.Contains(skill.Id));
            if (selectedSkill is null || selectedSkill.Id == (uint)skillId)
                return selectedSkill is not null;

            List<CharacterSkill> normalizedSkills = new();
            bool inserted = false;
            foreach (CharacterSkill characterSkill in skills)
            {
                if (!groupSkillIds.Contains(characterSkill.Id))
                {
                    normalizedSkills.Add(characterSkill);
                }
                else if (!inserted)
                {
                    normalizedSkills.Add(new CharacterSkill
                    {
                        Id = (uint)skillId,
                        Level = selectedSkill.Level
                    });
                    inserted = true;
                }
            }

            character.SkillList = normalizedSkills;
            changed = true;
            return true;
        }

        /// <summary>
        /// Enhance upgrade rows are keyed per skill and ordered by Id; the ordinal is the level
        /// (level 0 = unlock, last row = terminal/max). Derived by ordering rather than a Level
        /// column so it stays correct across the authoritative EnhanceSkillUpgrade projection.
        /// </summary>
        public static List<EnhanceSkillUpgradeTable> OrderedEnhanceSkillUpgrades(int skillId)
        {
            return EnhanceSkillUpgradesBySkillId.TryGetValue(skillId, out IReadOnlyList<EnhanceSkillUpgradeTable>? rows)
                ? rows.OrderBy(row => row.Id).ToList()
                : new();
        }

        public static int EnhanceSkillMaxLevel(int skillId)
        {
            int rowCount = EnhanceSkillUpgradesBySkillId.TryGetValue(skillId, out IReadOnlyList<EnhanceSkillUpgradeTable>? rows)
                ? rows.Count
                : 0;
            return Math.Max(0, rowCount - 1);
        }

        /// <summary>
        /// Leap/awaken skill lists hold exactly one active skill per owned enhance group. Prunes
        /// foreign skills, clamps out-of-range levels, and de-duplicates to one entry per group.
        /// Never grants locked groups (an absent group stays locked).
        /// </summary>
        private bool NormalizeEnhanceSkillsForCharacter(CharacterData character)
        {
            if (character.EnhanceSkillList is null)
            {
                character.EnhanceSkillList = new();
                return true;
            }

            EnhanceSkillTable? enhanceRow = EnhanceSkillsByCharacterId.GetValueOrDefault((int)character.Id);
            Dictionary<int, int> skillToGroupId = new();
            Dictionary<int, List<int>> groupSkillsById = new();
            if (enhanceRow is not null)
            {
                IReadOnlyDictionary<int, EnhanceSkillGroupTable> enhanceGroupsById = EnhanceSkillGroupsById;
                foreach (int groupId in enhanceRow.SkillGroupId.Where(id => id > 0).Distinct())
                {
                    if (!enhanceGroupsById.TryGetValue(groupId, out EnhanceSkillGroupTable? group))
                        continue;
                    List<int> skills = group.SkillId.Where(id => id > 0).Distinct().ToList();
                    if (skills.Count == 0)
                        continue;
                    groupSkillsById[groupId] = skills;
                    foreach (int skillId in skills)
                        skillToGroupId[skillId] = groupId;
                }
            }

            if (skillToGroupId.Count == 0)
            {
                if (character.EnhanceSkillList.Count == 0)
                    return false;
                character.EnhanceSkillList.Clear();
                return true;
            }

            bool changed = false;
            List<CharacterSkill> kept = new();
            foreach (CharacterSkill skill in character.EnhanceSkillList)
            {
                if (!skillToGroupId.ContainsKey((int)skill.Id))
                {
                    changed = true;
                    continue;
                }

                int maxLevel = EnhanceSkillMaxLevel((int)skill.Id);
                if (skill.Level < 1 || skill.Level > maxLevel)
                {
                    skill.Level = Math.Clamp(skill.Level, 1, Math.Max(1, maxLevel));
                    changed = true;
                }
                kept.Add(skill);
            }

            HashSet<int> seenGroups = new();
            List<CharacterSkill> deduped = new();
            foreach (CharacterSkill skill in kept)
            {
                if (!seenGroups.Add(skillToGroupId[(int)skill.Id]))
                {
                    changed = true;
                    continue;
                }
                deduped.Add(skill);
            }

            if (deduped.Count != character.EnhanceSkillList.Count)
                changed = true;
            character.EnhanceSkillList = deduped;
            return changed;
        }

        private static Character Create(long uid)
        {
            Character character = new()
            {
                Uid = uid,
                Characters = new(),
                Equips = new(),
                Fashions = new(),
                WeaponFashions = new(),
                Partners = new()
            };
            // Lucia havers by default
            character.AddCharacter(1021001);

            try
            {
                collection.InsertOne(character);
                return character;
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                Character? existing = collection.Find(x => x.Uid == uid).FirstOrDefault();
                if (existing is not null)
                    return existing;
                throw;
            }
        }

        public static CharacterQualityFragmentTable? GetMinCharacterFragment(int id)
        {
            if (!CharacterQualitiesByCharacterId.TryGetValue(id, out IReadOnlyList<CharacterQualityTable>? qualities) || qualities.Count == 0)
                return null;

            int characterMinQuality = qualities.Min(x => x.Quality);
            return CharacterQualityFragmentsByQuality.GetValueOrDefault(characterMinQuality);
        }

        public static bool IsOwnableCharacter(uint id)
        {
            return id <= int.MaxValue && ownableCharacterIds.Value.Contains((int)id);
        }

        /// <summary>
        /// Don't forget to send Equip, Fashion, and the Character notify after using this!
        /// </summary>
        /// <param name="id"></param>
        /// <exception cref="ServerCodeException"></exception>
        public AddCharacterRet AddCharacter(uint id, int level = 1)
        {
            AddCharacterRet ret = new();
            CharacterTable? character = id <= int.MaxValue ? CharactersById.GetValueOrDefault((int)id) : null;
            CharacterSkillTable? characterSkill = id <= int.MaxValue ? CharacterSkillsByCharacterId.GetValueOrDefault((int)id) : null;
            CharacterQualityTable? characterQuality = id <= int.MaxValue && CharacterQualitiesByCharacterId.TryGetValue((int)id, out IReadOnlyList<CharacterQualityTable>? qualities)
                ? qualities.OrderBy(x => x.Quality).FirstOrDefault()
                : null;
            if (!IsOwnableCharacter(id) || character is null || characterSkill is null || characterQuality is null)
            {
                // CharacterManagerGetCharacterDataNotFound
                throw new ServerCodeException("Invalid character id!", 20009021);
            }
            if (Characters.FirstOrDefault(x => x.Id == character.Id) is not null)
            {
                // CharacterManagerCreateCharacterAlreadyExist
                throw new ServerCodeException("Character already obtained!", 20009022);
            }
            
            CharacterData characterData = new()
            {
                Id = (uint)character.Id,
                Level = level,
                Exp = 0,
                Quality = characterQuality.Quality,
                InitQuality = characterQuality.Quality,
                Star = 0,
                Grade = 1,
                FashionId = (uint)character.DefaultNpcFashtionId,
                CreateTime = DateTimeOffset.Now.ToUnixTimeSeconds(),
                TrustLv = 1,
                TrustExp = 0,
                Ability = 0,
                LiberateLv = 1,
                CharacterHeadInfo = new()
                {
                    HeadFashionId = (uint)character.DefaultNpcFashtionId,
                    HeadFashionType = 0
                }
            };

            characterData.SkillList.AddRange(BuildInitialCharacterSkills(characterData, characterSkill));
            if (character.DefaultNpcFashtionId > 0)
            {
                FashionList fashion = new()
                {
                    Id = character.DefaultNpcFashtionId,
                    IsLock = false
                };
                Fashions.Add(fashion);
                ret.Fashion = fashion;
            }
            if (character.EquipId > 0)
                ret.Equip = AddEquip((uint)character.EquipId, character.Id);

            Characters.Add(characterData);
            ret.Character = characterData;
            return ret;
        }

        public CharacterData? AddCharacterExp(int characterId, int exp, int maxLvl = 0)
        {
            CharacterTable? characterData = CharactersById.GetValueOrDefault(characterId);
            var character = Characters.FirstOrDefault(x => x.Id == characterId);

            if (character is null || characterData is null)
            {
                return character;
            }

            int? highestConfiguredLevel = characterMaxLevelByType.TryGetValue(characterData.LevelUpTemplateId, out int configuredMax)
                ? configuredMax
                : null;

            int remainingExp = Math.Max(0, exp);
            while (true)
            {
                if (highestConfiguredLevel is not null && character.Level >= highestConfiguredLevel.Value)
                {
                    character.Exp = 0;
                    break;
                }

                if (!characterLevelUpByTypeAndLevel.TryGetValue((characterData.LevelUpTemplateId, character.Level), out CharacterLevelUpTemplate? levelUpTemplate))
                {
                    break;
                }

                bool reachedLevelCap = maxLvl > 0 && character.Level >= maxLvl;
                if (reachedLevelCap)
                {
                    character.Exp = (uint)Math.Min(levelUpTemplate.Exp, (int)character.Exp + remainingExp);
                    break;
                }

                bool hasNextLevelTemplate = characterLevelUpByTypeAndLevel.ContainsKey((characterData.LevelUpTemplateId, character.Level + 1));
                if (!hasNextLevelTemplate)
                {
                    break;
                }

                int expNeeded = Math.Max(0, levelUpTemplate.Exp - (int)character.Exp);
                if (expNeeded > remainingExp)
                {
                    character.Exp += (uint)remainingExp;
                    break;
                }

                remainingExp -= expNeeded;
                character.Level++;
                character.Exp = 0;

                if (remainingExp <= 0)
                {
                    break;
                }
            }

            return character;
        }

        public static IReadOnlyList<uint> ResolveCharacterSkillIdsForGroupId(int skillGroupId) =>
            CharacterSkillGroupsById.TryGetValue(skillGroupId, out CharacterSkillGroupTable? group)
                ? group.SkillId.Select(Convert.ToUInt32).ToArray()
                : [];

        /// <summary>
        /// Highest level with a CharacterSkillLevelEffect row, i.e. the highest level the client can
        /// construct. The CharacterSkillUpgrade terminal row sometimes carries real costs instead of
        /// being a costless marker, so upgrade-row costs alone over-state the ceiling for short-level
        /// skills (QTE/signature/ultimate) and would let the server grant an unconstructible level.
        /// </summary>
        public static int CharacterSkillMaxLevel(int skillId)
        {
            if (!CharacterSkillLevelEffectsBySkillId.TryGetValue(skillId, out IReadOnlyList<CharacterSkillLevelEffectTable>? effects))
                return 0;

            int maxLevel = 0;
            foreach (CharacterSkillLevelEffectTable row in effects)
            {
                if (row.Level > maxLevel)
                    maxLevel = row.Level;
            }
            return maxLevel;
        }

        public UpgradeCharacterSkillResult UpgradeCharacterSkillGroup(int skillGroupId, int count, IReadOnlyCollection<int> gatherRewards)
        {
            HashSet<uint> affectedCharacters = new();
            int totalCoinCost = 0;
            int totalSkillPointCost = 0;
            int finalLevel = 0;
            IReadOnlyList<uint> affectedSkills = ResolveCharacterSkillIdsForGroupId(skillGroupId);
            if (count <= 0 || affectedSkills.Count == 0)
            {
                // CharacterSkillGroupNotFound / invalid count. Never acknowledge an unrealizable upgrade.
                throw new ServerCodeException("Invalid skill group or upgrade count!", 20009021);
            }

            foreach (uint skillId in affectedSkills)
            {
                int skillMaxLevel = CharacterSkillMaxLevel((int)skillId);
                foreach (CharacterData character in Characters.Where(character => character.SkillList.Any(skill => skill.Id == skillId)))
                {
                    CharacterSkill characterSkill = character.SkillList.First(skill => skill.Id == skillId);
                    int targetLevel = characterSkill.Level + count;

                    for (int level = characterSkill.Level; level < targetLevel; level++)
                    {
                        // Reject any transition into a level the client cannot construct; level 0 data
                        // means the skill is not levelable at all.
                        if (skillMaxLevel <= 0 || level >= skillMaxLevel)
                        {
                            // CharacterSkillMaxLevel
                            throw new ServerCodeException("Skill already maxed!", 20009014);
                        }
                        CharacterSkillUpgradeTable? skillUpgrade = skillId <= int.MaxValue
                            ? CharacterSkillUpgradesBySkillAndLevel.GetValueOrDefault(((int)skillId, level))
                            : null;
                        // A missing or cost-less transition row marks the terminal (max) level.
                        if (skillUpgrade is null
                            || (skillUpgrade.UseCoin.GetValueOrDefault() == 0 && skillUpgrade.UseSkillPoint.GetValueOrDefault() == 0))
                        {
                            // CharacterSkillMaxLevel
                            throw new ServerCodeException("Skill already maxed!", 20009014);
                        }
                        if (!MeetsCharacterSkillCondition(character, skillUpgrade.ConditionId, gatherRewards))
                        {
                            // CharacterSkillConditionNotMet
                            throw new ServerCodeException("Skill condition not met!", 20009021);
                        }
                        totalCoinCost += skillUpgrade.UseCoin ?? 0;
                        totalSkillPointCost += skillUpgrade.UseSkillPoint ?? 0;
                        finalLevel = level + 1;
                    }
                    finalLevel = Math.Max(finalLevel, targetLevel);
                    affectedCharacters.Add(character.Id);
                }
            }

            // No mutation here: the caller validates aggregate inventory against these costs first,
            // then applies the level deltas so the transaction stays atomic.
            return new UpgradeCharacterSkillResult()
            {
                AffectedCharacters = affectedCharacters.ToList(),
                CoinCost = totalCoinCost,
                SkillPointCost = totalSkillPointCost,
                Level = finalLevel
            };
        }

        public static bool MeetsCharacterSkillCondition(CharacterData character, IReadOnlyList<int>? conditionIds,
            IReadOnlyCollection<int> gatherRewards, long? playerLevel = null)
        {
            if (conditionIds is null || conditionIds.Count == 0)
                return true;

            IReadOnlyDictionary<int, ConditionTable> conditions = ConditionsById;
            return conditionIds.Where(id => id > 0)
                .All(id => MeetsCharacterSkillCondition(character, playerLevel, id, conditions, gatherRewards, 0));
        }
        private static bool MeetsCharacterSkillCondition(CharacterData character, IReadOnlyList<int>? conditionIds,
            IReadOnlyCollection<int> gatherRewards, CharacterSkillTableIndexes tableIndexes)
        {
            if (conditionIds is null || conditionIds.Count == 0)
                return true;

            IReadOnlyDictionary<int, ConditionTable> conditions = tableIndexes.ConditionsById;
            return conditionIds.Where(id => id > 0)
                .All(id => MeetsCharacterSkillCondition(character, null, id, conditions, gatherRewards, 0));
        }


        private static bool MeetsCharacterSkillCondition(CharacterData character, long? playerLevel, int conditionId,
            IReadOnlyDictionary<int, ConditionTable> conditions, IReadOnlyCollection<int> gatherRewards, int depth)
        {
            if (depth > 32 || !conditions.TryGetValue(conditionId, out ConditionTable? condition))
                return false;
            if (!string.IsNullOrWhiteSpace(condition.Formula))
            {
                int position = 0;
                return ParseConditionOr(condition.Formula, ref position, character, playerLevel, conditions, gatherRewards, depth + 1)
                    && position == condition.Formula.Length;
            }
            if (condition.Params.Count == 0)
                return false;

            return condition.Type switch
            {
                // The client checks claimed exhibition milestones, not the character's cached LiberateLv.
                11102 => condition.Params.Count >= 2
                    && ExhibitionRewardsByCharacterId.TryGetValue(condition.Params[0], out IReadOnlyList<ExhibitionRewardTable>? rewards)
                    && rewards.Any(reward =>
                        reward.LevelId >= condition.Params[1]
                        && gatherRewards.Contains(reward.Id)),
                13103 => character.Level >= condition.Params[0],
                10101 => playerLevel is not null && playerLevel >= condition.Params[0],
                13105 => character.Quality > condition.Params[0]
                    || character.Quality == condition.Params[0]
                    && (condition.Params.Count <= 2 || character.Star >= condition.Params[2]),
                13116 => condition.Params.Count >= 2
                    && character.EnhanceSkillList.Any(skill =>
                        skill.Id == (uint)condition.Params[0] && skill.Level >= condition.Params[1]),
                _ => false
            };
        }

        private static bool ParseConditionOr(string formula, ref int position, CharacterData character, long? playerLevel,
            IReadOnlyDictionary<int, ConditionTable> conditions, IReadOnlyCollection<int> gatherRewards, int depth)
        {
            bool result = ParseConditionAnd(formula, ref position, character, playerLevel, conditions, gatherRewards, depth);
            while (position < formula.Length && formula[position] == '|')
            {
                position++;
                bool right = ParseConditionAnd(formula, ref position, character, playerLevel, conditions, gatherRewards, depth);
                result |= right;
            }
            return result;
        }

        private static bool ParseConditionAnd(string formula, ref int position, CharacterData character, long? playerLevel,
            IReadOnlyDictionary<int, ConditionTable> conditions, IReadOnlyCollection<int> gatherRewards, int depth)
        {
            bool result = ParseConditionPrimary(formula, ref position, character, playerLevel, conditions, gatherRewards, depth);
            while (position < formula.Length && formula[position] == '&')
            {
                position++;
                bool right = ParseConditionPrimary(formula, ref position, character, playerLevel, conditions, gatherRewards, depth);
                result &= right;
            }
            return result;
        }

        private static bool ParseConditionPrimary(string formula, ref int position, CharacterData character, long? playerLevel,
            IReadOnlyDictionary<int, ConditionTable> conditions, IReadOnlyCollection<int> gatherRewards, int depth)
        {
            while (position < formula.Length && char.IsWhiteSpace(formula[position]))
                position++;
            if (position < formula.Length && formula[position] == '(')
            {
                position++;
                bool result = ParseConditionOr(formula, ref position, character, playerLevel, conditions, gatherRewards, depth);
                if (position >= formula.Length || formula[position++] != ')')
                    return false;
                return result;
            }

            int id = 0;
            int start = position;
            while (position < formula.Length && char.IsAsciiDigit(formula[position]))
                id = checked(id * 10 + formula[position++] - '0');
            return position > start
                && MeetsCharacterSkillCondition(character, playerLevel, id, conditions, gatherRewards, depth);
        }

        public EquipData? AddEquip(uint equipId, int characterId = 0, int level = 1)
        {
            EquipTable? equip = ResolveEquipTemplate(equipId);
            if (equip is null)
                return null;

            EquipData equipData = new()
            {
                Id = NextEquipId,
                TemplateId = equipId,
                CharacterId = characterId,
                Level = level,
                Exp = 0,
                Breakthrough = 0,
                ResonanceInfo = new(),
                UnconfirmedResonanceInfo = new(),
                AwakeSlotList = new(),
                IsLock = false,
                CreateTime = (uint)DateTimeOffset.Now.ToUnixTimeSeconds(),
                IsRecycle = false
            };
            
            Equips.Add(equipData);
            return equipData;
        }

        public EquipData? AddEquipExp(int equipId, int exp)
        {
            var equip = Equips.FirstOrDefault(x => x.Id == equipId);
            EquipTable? equipData = equip is null ? null : ResolveEquipTemplate(equip.TemplateId);
            EquipBreakThroughTable? equipBreakThroughTable = equip is null
                ? null
                : ResolveEquipBreakThrough(equip.TemplateId, equip.Breakthrough);

            if (equip is not null && equipData is not null && equipBreakThroughTable is not null)
            {
                equipLevelUpByTemplateAndLevel.TryGetValue((equipBreakThroughTable.LevelUpTemplateId, equip.Level), out EquipLevelUpTemplate? levelUpTemplate);

                if (levelUpTemplate is not null && exp > 0)
                {
                    if (levelUpTemplate.Exp <= 0)
                        return equip;

                    if ((long)exp + equip.Exp < levelUpTemplate.Exp)
                    {
                        equip.Exp += exp;
                    }
                    else if (equip.Level < equipBreakThroughTable.LevelLimit)
                    {
                        equip.Level++;
                        exp -= levelUpTemplate.Exp - equip.Exp;
                        equip.Exp = 0;
                        return AddEquipExp(equipId, exp);
                    }
                    else
                    {
                        equip.Exp = levelUpTemplate.Exp;
                    }
                }
            }

            return equip;
        }

        public int GetEquipExpRequiredToReach(int equipId, int targetLevel, int targetExp = 0)
        {
            var equip = Equips.FirstOrDefault(x => x.Id == equipId);
            EquipBreakThroughTable? equipBreakThroughTable = equip is null
                ? null
                : ResolveEquipBreakThrough(equip.TemplateId, equip.Breakthrough);
            if (equip is null || equipBreakThroughTable is null)
                return 0;

            int currentLevel = Math.Min(equip.Level, equipBreakThroughTable.LevelLimit);
            int clampedTargetLevel = Math.Clamp(targetLevel, currentLevel, equipBreakThroughTable.LevelLimit);
            int currentExp = Math.Max(0, equip.Exp);
            int requiredExp = 0;

            for (int level = currentLevel; level < clampedTargetLevel; level++)
            {
                if (!equipLevelUpByTemplateAndLevel.TryGetValue((equipBreakThroughTable.LevelUpTemplateId, level), out EquipLevelUpTemplate? levelUpTemplate))
                    return requiredExp;

                requiredExp += Math.Max(0, levelUpTemplate.Exp - (level == currentLevel ? currentExp : 0));
            }

            if (clampedTargetLevel == currentLevel)
            {
                requiredExp += Math.Max(0, targetExp - currentExp);
            }
            else if (targetExp > 0)
            {
                equipLevelUpByTemplateAndLevel.TryGetValue((equipBreakThroughTable.LevelUpTemplateId, clampedTargetLevel), out EquipLevelUpTemplate? targetLevelTemplate);
                requiredExp += Math.Min(targetExp, targetLevelTemplate?.Exp ?? targetExp);
            }

            return Math.Max(0, requiredExp);
        }


        public bool NormalizePartnerMainSkillForCarrier(PartnerData partner)
        {
            PartnerSkillData? activeSkill = partner.SkillList?.FirstOrDefault(skill => skill.Type == 1);
            if (activeSkill is null)
                return false;

            PartnerSkillTable? skillConfig = PartnerSkillsByPartnerId.GetValueOrDefault(partner.TemplateId);
            int mainSkillGroupId = activeSkill.Id / 10;
            PartnerMainSkillGroupTable? mainSkillGroup = (skillConfig?.MainSkillGroupId.Contains(mainSkillGroupId) ?? false)
                ? PartnerMainSkillGroupsById.GetValueOrDefault(mainSkillGroupId)
                : null;
            int element = partner.CharacterId == 0
                ? 1
                : CharactersById.GetValueOrDefault(partner.CharacterId)?.Element ?? 1;
            int elementIndex = mainSkillGroup?.Element.IndexOf(element) ?? -1;
            if (mainSkillGroup is null || elementIndex < 0 || elementIndex >= mainSkillGroup.SkillId.Count)
                return false;

            int expectedSkillId = mainSkillGroup.SkillId[elementIndex];
            if (activeSkill.Id == expectedSkillId)
                return false;

            activeSkill.Id = expectedSkillId;
            return true;
        }

        public void Save()
        {
            if (DryRun.Active)
                return;
            collection.ReplaceOne(Builders<Character>.Filter.Eq(x => x.Id, Id), this);
        }

        public void SaveChecked()
        {
            if (DryRun.Active)
                return;
            ReplaceOneResult result = collection.ReplaceOne(
                Builders<Character>.Filter.Eq(x => x.Id, Id),
                this);
            if (!result.IsAcknowledged || result.MatchedCount != 1)
            {
                string matchCount = result.IsAcknowledged ? result.MatchedCount.ToString() : "unacknowledged";
                throw new MongoException($"Character save for uid {Uid} matched {matchCount} documents.");
            }
        }

        [BsonId]
        public ObjectId Id { get; set; }

        [BsonElement("uid")]
        [BsonRequired]
        public long Uid { get; set; }

        [BsonElement("characters")]
        [BsonRequired]
        public List<CharacterData> Characters { get; set; }

        [BsonElement("applied_reward_claims")]
        public List<string> AppliedRewardClaims { get; set; } = new();
        
        [BsonElement("equips")]
        [BsonRequired]
        public List<EquipData> Equips { get; set; }
        
        [BsonElement("fashions")]
        [BsonRequired]
        public List<FashionList> Fashions { get; set; }

        [BsonElement("fashion_colors")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, List<int>> FashionColors { get; set; } = new();

        [BsonElement("weaponFashions")]
        public List<WeaponFashionData> WeaponFashions { get; set; } = new();

        [BsonElement("partners")]
        public List<PartnerData> Partners { get; set; } = new();

        [BsonElement("score_titles")]
        public List<NotifyScoreTitleData.NotifyScoreTitleDataTitleInfo> ScoreTitles { get; set; } = new();
    }

    public struct UpgradeCharacterSkillResult
    {
        public int CoinCost { get; init; }
        public int SkillPointCost { get; init; }
        public int Level { get; init; }
        public List<uint> AffectedCharacters { get; init; }
    }

    public partial class CharacterLevelUpTemplate
    {
        [JsonProperty("Level")]
        public int Level { get; set; }

        [JsonProperty("Exp")]
        public int Exp { get; set; }

        [JsonProperty("AllExp")]
        public int AllExp { get; set; }

        [JsonProperty("Type")]
        public int Type { get; set; }
    }

    public partial class EquipLevelUpTemplate
    {
        [JsonProperty("Level")]
        public int Level { get; set; }

        [JsonProperty("Exp")]
        public int Exp { get; set; }

        [JsonProperty("AllExp")]
        public int AllExp { get; set; }

        [JsonProperty("TemplateId")]
        public int TemplateId { get; set; }
    }

    public struct AddCharacterRet
    {
        public CharacterData Character { get; set; }
        public EquipData? Equip { get; set; }
        public FashionList Fashion { get; set; }
    }
}
