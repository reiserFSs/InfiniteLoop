using System.Text;
using AscNet.Common;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.attrib;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.character.skill;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.item;
using AscNet.Table.V2.share.partner;
using AscNet.Table.V2.share.player;

namespace AscNet.GameServer.Commands
{
    [CommandName("account")]
    internal sealed class AccountCommand : Command
    {
        // Core currencies and R&D tickets topped up by /account all (clamped to Item.tsv / GlobalItemMaxCount).
        private static readonly int[] AccountCurrencyItemIds =
        [
            Inventory.Coin,
            Inventory.PaidGem,
            Inventory.FreeGem,
            Inventory.ActionPoint,
            Inventory.HongKa,
            Inventory.SkillPoint,
            Inventory.DormCoin,
            Inventory.FurnitureCoin,
            Inventory.AClassInverMaterial,
            Inventory.SClassInverMaterial,
            Inventory.SRankUniframeMaterial,
            61,    // A-Rank Structure Material
            62,    // S-Rank Structure Material
            50000, // Basic Construct R&D Ticket
            50001, // Basic Weapon R&D Ticket
            50003, // Target Weapon R&D Ticket
            50005, // Event Construct R&D Ticket
            50006, // Event Weapon R&D Ticket
            50009, // CUB R&D Ticket
            62738
        ];

        public AccountCommand(Session session, string[] args, bool validate = true) : base(session, args, validate) { }

        public override string Help =>
            "Account preset helper powered by GrayRavens meta builds. Forms: " +
            "/account all [endgame|ppc|wz|support|affix|highdiff] | " +
            "/account build <characterId|all> [endgame|ppc|wz|support|affix|highdiff] | " +
            "/account presets <characterId>. " +
            "/account all maxes commandant level, currencies/tickets, coatings, all constructs, CUBs, and meta gear.";

        [Argument(0, @"^(all|build|presets)$", "Operation: all, build or presets", ArgumentFlags.IgnoreCase)]
        string Op { get; set; } = string.Empty;

        [Argument(1, @"^([0-9]+|all|endgame|ppc|wz|support|affix|highdiff)$", "For 'all': optional preset tag; for 'build': characterId or 'all'; for 'presets': characterId", ArgumentFlags.Optional | ArgumentFlags.IgnoreCase)]
        string Target { get; set; } = string.Empty;

        [Argument(2, @"^(endgame|ppc|wz|support|affix|highdiff)$", "Optional meta preset tag (default: endgame)", ArgumentFlags.Optional | ArgumentFlags.IgnoreCase)]
        string Preset { get; set; } = string.Empty;

        private static CommandMessageCallbackException Fail(string message) => new(message);

        public override void Execute()
        {
            string op = Op.ToLowerInvariant();
            switch (op)
            {
                case "all":
                    if (Preset != "")
                        throw Fail("Usage: /account all [endgame|ppc|wz|support|affix|highdiff]");
                    if (Target != "" && !MetaBuildCatalog.IsValidPresetTag(Target))
                        throw Fail($"Unknown preset tag '{Target}'. Valid: {string.Join(", ", MetaBuildCatalog.PresetTags)}.");
                    ExecuteAll(string.IsNullOrEmpty(Target) ? "endgame" : Target.ToLowerInvariant());
                    break;
                case "build":
                    if (string.IsNullOrEmpty(Target) || MetaBuildCatalog.IsValidPresetTag(Target))
                        throw Fail("Usage: /account build <characterId|all> [endgame|ppc|wz|support|affix|highdiff]");
                    ExecuteBuild(Target.ToLowerInvariant(), string.IsNullOrEmpty(Preset) ? "endgame" : Preset.ToLowerInvariant());
                    break;
                case "presets":
                    if (Preset != "" || !uint.TryParse(Target, out uint charId))
                        throw Fail("Usage: /account presets <characterId>");
                    ExecutePresets(charId);
                    break;
                default:
                    throw Fail(Help);
            }
        }

        private void ExecutePresets(uint characterId)
        {
            CharacterTable? row = TableReaderV2.Parse<CharacterTable>().Find(c => c.Id == characterId);
            if (row is null)
                throw Fail($"Unknown character id {characterId}.");
            IReadOnlyList<(string Tag, MetaBuildPreset Preset)> presets = MetaBuildCatalog.GetAvailablePresets(characterId);
            if (presets.Count == 0)
                throw Fail($"No meta builds available for {characterId} ({row.LogName}).");

            StringBuilder sb = new($"Presets for {characterId} ({row.LogName}):");
            foreach ((string tag, MetaBuildPreset preset) in presets)
            {
                sb.Append($"\n  [{tag}] {preset.Name} ({preset.Source}): {preset.Summary}");
            }
            throw Fail(sb.ToString());
        }

        private void ExecuteAll(string requestedPreset)
        {
            // 1. Commandant level -> max
            int maxPlayerLevel = TableReaderV2.Parse<PlayerTable>().Select(x => x.Level).DefaultIfEmpty((int)session.player.PlayerData.Level).Max();
            session.player.PlayerData.Level = maxPlayerLevel;
            session.ExpSanityCheck();

            // 2. Currencies & tickets -> safe cap
            List<Item> changedItems = TopUpCurrencies();

            // 3. Unlock all ownable constructs
            HashSet<uint> ownedIds = session.character.Characters.Select(c => c.Id).ToHashSet();
            List<Reward> missingChars = TableReaderV2.Parse<CharacterTable>()
                .Where(c => Character.IsOwnableCharacter((uint)c.Id) && !ownedIds.Contains((uint)c.Id))
                .Select(c => new Reward { Id = c.Id, Type = RewardType.Character })
                .ToList();
            RewardApplicationResult? addCharResult = missingChars.Count > 0 ? RewardHandler.ApplyRewards(missingChars, session) : null;

            // 4. Unlock all addable CUBs and max them
            session.character.Partners ??= [];
            List<PartnerData> addedPartnersList = [];
            List<PartnerData> changedPartners = EnsureAndMaxAllPartners(addedPartnersList);

            // 5. Max every construct + apply meta gear preset + clamp/max skills AFTER gear/resonances/overrun
            List<CharacterData> targets = session.character.Characters.ToList();
            List<int> newGatherIds = [];
            List<EquipData> changedEquips = [];
            int fallbackCount = 0;
            int exactPresetCount = 0;
            foreach (CharacterData character in targets)
            {
                CharacterCommand.MaxProgress(session, character, newGatherIds);
                if (MetaBuildCatalog.TryGetBuild(character.Id, requestedPreset, out MetaBuildPreset build, out string resolved))
                {
                    if (resolved.Equals(requestedPreset, StringComparison.OrdinalIgnoreCase))
                        exactPresetCount++;
                    else
                        fallbackCount++;
                    ApplyMetaGear(character, build, changedEquips, changedPartners, addedPartnersList);
                }
                CharacterCommand.MaxSkills(session, character);
            }

            // 6. Reconcile portraits & persist everything before pushes
            List<HeadPortraitList> grantedHeads = [];
            bool evolutionHeadsChanged = EvolutionHeadPortraitModule.ReconcileOwnedCharacters(session, grantedHeads);
            session.inventory.SaveChecked();
            session.character.SaveChecked();
            session.player.SaveChecked();

            // 7. Send consolidated pushes
            session.SendPush(new NotifyPlayerLevel { Level = (int)session.player.PlayerData.Level });
            MentorModule.OnPlayerLevelChanged(session);
            ArenaModule.OnPlayerLevelChanged(session);
            BossModule.OnPlayerLevelChanged(session);
            P2P.P2PBridge.SyncLocalProfile(session);
            if (changedItems.Count > 0)
                session.SendPush(new NotifyItemDataList { ItemDataList = changedItems });
            addCharResult?.SendPushes(session);
            foreach (int gid in newGatherIds)
                session.SendPush(new NotifyGatherReward { Id = gid });
            if (grantedHeads.Count > 0)
                session.SendPush(new NotifyHeadPortraitInfos { Heads = grantedHeads });
            if (evolutionHeadsChanged)
                session.SendPush(EvolutionHeadPortraitModule.BuildNotify(session.player));
            if (changedEquips.Count > 0)
                session.SendPush(new NotifyEquipDataList { EquipDataList = changedEquips.DistinctBy(e => e.Id).ToList() });
            PushPartners(addedPartnersList, changedPartners);
            session.SendPush(new NotifyCharacterDataList { CharacterDataList = targets });

            // 8. Unlock all character coatings, colors & weapon coatings (saves + pushes internally)
            CoatingCommand.UnlockAll(session);

            throw Fail(
                $"Account maxed (preset '{requestedPreset}'): Lv{maxPlayerLevel}, {changedItems.Count} currencies, " +
                $"{targets.Count} constructs ({missingChars.Count} added; {exactPresetCount} exact, {fallbackCount} fallback to endgame), " +
                $"{session.character.Partners.Count} CUBs ({addedPartnersList.Count} added), all coatings unlocked.");
        }

        private void ExecuteBuild(string target, string requestedPreset)
        {
            List<CharacterData> targets = target == "all"
                ? session.character.Characters.ToList()
                : [session.character.Characters.Find(c => c.Id == (uint)Miscs.ParseIntOr(target))
                    ?? throw Fail($"Character {target} is not owned. Use /character add {target} first.")];
            if (targets.Count == 0)
                throw Fail("No owned characters.");

            session.character.Partners ??= [];
            List<int> newGatherIds = [];
            List<EquipData> changedEquips = [];
            List<PartnerData> addedPartners = [];
            List<PartnerData> changedPartners = [];
            List<string> notes = [];

            foreach (CharacterData character in targets)
            {
                CharacterCommand.MaxProgress(session, character, newGatherIds);
                if (MetaBuildCatalog.TryGetBuild(character.Id, requestedPreset, out MetaBuildPreset build, out string resolved))
                {
                    ApplyMetaGear(character, build, changedEquips, changedPartners, addedPartners);
                    if (targets.Count == 1)
                        notes.Add($"{character.Id} -> [{resolved}] {build.Name} ({build.Summary})");
                    else
                        notes.Add($"{character.Id}:{resolved}");
                }
                else
                {
                    notes.Add($"{character.Id}: no build found.");
                }
                CharacterCommand.MaxSkills(session, character);
            }

            List<HeadPortraitList> grantedHeads = [];
            bool evolutionHeadsChanged = EvolutionHeadPortraitModule.ReconcileOwnedCharacters(session, grantedHeads);
            session.character.SaveChecked();
            if (newGatherIds.Count > 0 || evolutionHeadsChanged)
                session.player.SaveChecked();
            foreach (int gid in newGatherIds)
                session.SendPush(new NotifyGatherReward { Id = gid });
            if (grantedHeads.Count > 0)
                session.SendPush(new NotifyHeadPortraitInfos { Heads = grantedHeads });
            if (evolutionHeadsChanged)
                session.SendPush(EvolutionHeadPortraitModule.BuildNotify(session.player));
            if (changedEquips.Count > 0)
                session.SendPush(new NotifyEquipDataList { EquipDataList = changedEquips.DistinctBy(e => e.Id).ToList() });
            PushPartners(addedPartners, changedPartners);
            session.SendPush(new NotifyCharacterDataList { CharacterDataList = targets });

            throw Fail(targets.Count == 1
                ? $"Applied meta build: {notes[0]}."
                : $"Applied preset '{requestedPreset}' to {targets.Count} construct(s).");
        }

        private List<Item> TopUpCurrencies()
        {
            Dictionary<int, ItemTable> itemTables = TableReaderV2.Parse<ItemTable>().ToDictionary(x => x.Id);
            List<Item> updated = [];
            foreach (int id in AccountCurrencyItemIds)
            {
                if (!itemTables.TryGetValue(id, out ItemTable? table))
                    continue;
                long cap = Inventory.GetMaxCount(table);
                Item? existing = session.inventory.Items.FirstOrDefault(x => x.Id == id);
                long current = existing?.Count ?? 0;
                if (current >= cap)
                    continue;
                long delta = cap - current;
                updated.Add(session.inventory.Do(id, (int)Math.Clamp(delta, 0, int.MaxValue)));
            }
            return updated;
        }

        private void PushPartners(List<PartnerData> added, List<PartnerData> changed)
        {
            List<PartnerData> distinctAdded = added.DistinctBy(p => p.Id).ToList();
            HashSet<int> addedIds = distinctAdded.Select(p => p.Id).ToHashSet();
            List<PartnerData> distinctUpdated = changed.DistinctBy(p => p.Id).Where(p => !addedIds.Contains(p.Id)).ToList();
            if (distinctAdded.Count == 0 && distinctUpdated.Count == 0)
                return;

            List<PartnerData> all = [.. distinctAdded, .. distinctUpdated];
            List<int> ops = [.. Enumerable.Repeat(1, distinctAdded.Count), .. Enumerable.Repeat(2, distinctUpdated.Count)];
            session.SendPush(new NotifyPartnerDataList { PartnerDataList = all, OperateTypes = ops });
            PartnerModule.SyncArchive(session);
        }

        private List<PartnerData> EnsureAndMaxAllPartners(List<PartnerData> addedPartners)
        {
            HashSet<int> addable = TableReaderV2.Parse<PartnerTable>().Select(r => r.Id)
                .Intersect(TableReaderV2.Parse<PartnerSkillTable>().Select(r => r.PartnerId))
                .ToHashSet();
            HashSet<int> owned = session.character.Partners!.Select(p => p.TemplateId).ToHashSet();
            foreach (int templateId in addable.Where(id => !owned.Contains(id)).Order())
            {
                PartnerData partner = PartnerModule.CreatePartner(PartnerModule.AllocatePartnerId(session.character), templateId);
                session.character.Partners!.Add(partner);
                addedPartners.Add(partner);
            }

            List<PartnerData> all = session.character.Partners!.ToList();
            foreach (PartnerData partner in all)
                PartnerCommand.MaxOut(partner);
            return all;
        }

        private void ApplyMetaGear(CharacterData character, MetaBuildPreset build, List<EquipData> changedEquips, List<PartnerData> changedPartners, List<PartnerData> addedPartners)
        {
            CharacterTable? charRow = TableReaderV2.Parse<CharacterTable>().Find(c => c.Id == character.Id);
            if (charRow is null)
                return;

            List<EquipResonanceTable> resTable = TableReaderV2.Parse<EquipResonanceTable>();
            List<AttribPoolTable> attribPools = TableReaderV2.Parse<AttribPoolTable>();
            List<WeaponSkillPoolTable> wskillPools = TableReaderV2.Parse<WeaponSkillPoolTable>();
            List<CharacterSkillPoolTable> cskillPools = TableReaderV2.Parse<CharacterSkillPoolTable>();
            List<CharacterSkillGroupTable> cskillGroups = TableReaderV2.Parse<CharacterSkillGroupTable>();
            CharacterSkillTable? charSkillRow = TableReaderV2.Parse<CharacterSkillTable>().Find(s => s.CharacterId == character.Id);
            HashSet<int> awakeSet = TableReaderV2.Parse<EquipAwakeTable>().Select(a => a.Id).ToHashSet();

            // 1. Weapon (site 0)
            if (build.WeaponId > 0)
            {
                EquipData? weapon = EnsureAndEquip(character, charRow, (uint)build.WeaponId, 0, changedEquips);
                if (weapon is not null)
                {
                    MaxEquipLevel(weapon);
                    ApplyWeaponResonances(weapon, character.Id, build.WeaponResonanceIds, resTable, wskillPools);
                    ApplyWeaponOverrun(weapon, character.Id, build.OverrunSuitId);
                    weapon.IsRecycle = false;
                    changedEquips.Add(weapon);
                }
            }

            // 2. Memories (sites 1..6)
            for (int i = 0; i < Math.Min(6, build.MemoryIds.Count); i++)
            {
                int memTemplateId = build.MemoryIds[i];
                if (memTemplateId <= 0)
                    continue;
                int site = i + 1;
                EquipData? memory = EnsureAndEquip(character, charRow, (uint)memTemplateId, site, changedEquips);
                if (memory is null)
                    continue;

                EquipBreakThroughTable? memStep = MaxEquipLevel(memory);
                MetaResonanceSpec? top = i < build.TopResonances.Count ? build.TopResonances[i] : null;
                MetaResonanceSpec? bot = i < build.BottomResonances.Count ? build.BottomResonances[i] : null;
                ApplyMemoryResonances(memory, (int)character.Id, top, bot, resTable, attribPools, cskillPools, cskillGroups, charSkillRow);

                memory.AwakeSlotList ??= [];
                bool atMaxMem = memStep is not null && memory.Breakthrough == memStep.Times && memory.Level == memStep.LevelLimit;
                HashSet<int> resonatedSlots = memory.ResonanceInfo.Select(r => r.Slot).ToHashSet();
                memory.AwakeSlotList.RemoveAll(existing => !resonatedSlots.Contains(Convert.ToInt32(existing)));
                if (build.Hypertune && awakeSet.Contains(memTemplateId) && atMaxMem)
                {
                    for (int slot = 1; slot <= 2; slot++)
                    {
                        if (resonatedSlots.Contains(slot) && !memory.AwakeSlotList.Any(existing => Convert.ToInt32(existing) == slot))
                            memory.AwakeSlotList.Add(slot);
                    }
                }
                memory.IsRecycle = false;
                changedEquips.Add(memory);
            }

            // 3. Recommended CUB (partner)
            if (build.PartnerTemplateId > 0)
            {
                PartnerData? partner = session.character.Partners!.Find(p => p.TemplateId == build.PartnerTemplateId);
                if (partner is null && TableReaderV2.Parse<PartnerSkillTable>().Any(s => s.PartnerId == build.PartnerTemplateId))
                {
                    partner = PartnerModule.CreatePartner(PartnerModule.AllocatePartnerId(session.character), build.PartnerTemplateId);
                    session.character.Partners!.Add(partner);
                    addedPartners.Add(partner);
                }
                if (partner is not null)
                {
                    foreach (PartnerData previous in session.character.Partners!.Where(p => p.Id != partner.Id && p.CharacterId == (int)character.Id))
                    {
                        previous.CharacterId = 0;
                        session.character.NormalizePartnerMainSkillForCarrier(previous);
                        changedPartners.Add(previous);
                    }
                    partner.CharacterId = (int)character.Id;
                    session.character.NormalizePartnerMainSkillForCarrier(partner);
                    PartnerCommand.MaxOut(partner);
                    changedPartners.Add(partner);
                }
            }
        }

        private EquipData? EnsureAndEquip(CharacterData character, CharacterTable charRow, uint templateId, int site, List<EquipData> changedEquips)
        {
            EquipTable? eqRow = Character.ResolveEquipTemplate(templateId);
            if (eqRow is null || eqRow.Site != site
                || (site == 0 && eqRow.Type != charRow.EquipType)
                || (eqRow.CharacterId != 0 && eqRow.CharacterId != (int)character.Id))
                return null;

            EquipData? target = session.character.Equips.Find(e => e.TemplateId == templateId && e.CharacterId == (int)character.Id)
                ?? session.character.Equips.Find(e => e.TemplateId == templateId && e.CharacterId == 0)
                ?? session.character.AddEquip(templateId);
            if (target is null)
                return null;

            foreach (EquipData previous in session.character.Equips.Where(e =>
                         e.Id != target.Id
                         && e.CharacterId == (int)character.Id
                         && Character.ResolveEquipTemplate(e.TemplateId)?.Site == site))
            {
                previous.CharacterId = 0;
                changedEquips.Add(previous);
            }

            target.CharacterId = (int)character.Id;
            target.IsRecycle = false;
            return target;
        }

        private static EquipBreakThroughTable? MaxEquipLevel(EquipData equip)
        {
            int maxBt = TableReaderV2.Parse<EquipBreakThroughTable>()
                .Where(row => (uint)row.EquipId == equip.TemplateId)
                .Select(row => row.Times)
                .DefaultIfEmpty(0)
                .Max();
            EquipBreakThroughTable? step = Character.ResolveEquipBreakThrough(equip.TemplateId, maxBt);
            if (step is null)
                return null;
            equip.Breakthrough = step.Times;
            equip.Level = step.LevelLimit;
            equip.Exp = 0;
            return step;
        }

        private void ApplyWeaponResonances(EquipData weapon, uint characterId, List<int> desiredSkillIds, List<EquipResonanceTable> resTable, List<WeaponSkillPoolTable> wskillPools)
        {
            EquipResonanceTable? er = resTable.Find(r => r.Id == weapon.TemplateId);
            if (er is null)
            {
                weapon.ResonanceInfo = [];
                weapon.UnconfirmedResonanceInfo.Clear();
                for (int s = 1; s <= 3; s++)
                    session.PendingEquipResonances.Remove((weapon.Id, s));
                return;
            }

            List<ResonanceInfo> list = [];
            HashSet<int> usedSkills = [];
            for (int slot = 1; slot <= 3; slot++)
            {
                weapon.UnconfirmedResonanceInfo.RemoveAll(info => info.Slot == slot);
                session.PendingEquipResonances.Remove((weapon.Id, slot));
                int poolId = er.WeaponSkillPoolId.ElementAtOrDefault(slot - 1);
                if (poolId <= 0)
                    continue;
                int skillId = slot - 1 < desiredSkillIds.Count ? desiredSkillIds[slot - 1] : 0;
                bool valid = skillId > 0 && !usedSkills.Contains(skillId) && wskillPools.Any(entry =>
                    entry.PoolId == poolId && entry.CharacterId == (int)characterId && entry.SkillId.Contains(skillId));
                if (!valid)
                    continue;
                usedSkills.Add(skillId);
                list.Add(new ResonanceInfo
                {
                    Slot = slot,
                    Type = EquipResonanceType.WeaponSkill,
                    CharacterId = (int)characterId,
                    TemplateId = skillId
                });
            }
            weapon.ResonanceInfo = list;
        }

        private static void ApplyWeaponOverrun(EquipData weapon, uint characterId, int overrunSuitId)
        {
            HashSet<int> levels = TableReaderV2.Parse<WeaponOverrunTable>()
                .Where(row => row.WeaponId == weapon.TemplateId && (row.CharacterId == 0 || row.CharacterId == (int)characterId))
                .Select(row => row.Level)
                .ToHashSet();
            int maxLevel = 0;
            while (levels.Contains(maxLevel + 1))
                maxLevel++;
            if (maxLevel <= 0)
                return;

            weapon.WeaponOverrunData ??= new();
            weapon.WeaponOverrunData.ActiveSuits ??= [];
            weapon.WeaponOverrunData.Level = maxLevel;
            if (overrunSuitId > 0 && TableReaderV2.Parse<EquipTable>().Any(e => e.SuitId == overrunSuitId && e.Quality == 6))
            {
                if (!weapon.WeaponOverrunData.ActiveSuits.Contains(overrunSuitId))
                    weapon.WeaponOverrunData.ActiveSuits.Add(overrunSuitId);
                weapon.WeaponOverrunData.ChoseSuit = overrunSuitId;
            }
        }

        private void ApplyMemoryResonances(
            EquipData memory,
            int characterId,
            MetaResonanceSpec? top,
            MetaResonanceSpec? bot,
            List<EquipResonanceTable> resTable,
            List<AttribPoolTable> attribPools,
            List<CharacterSkillPoolTable> cskillPools,
            List<CharacterSkillGroupTable> cskillGroups,
            CharacterSkillTable? charSkillRow)
        {
            EquipResonanceTable? er = resTable.Find(r => r.Id == memory.TemplateId);
            if (er is null)
            {
                memory.ResonanceInfo = [];
                memory.UnconfirmedResonanceInfo.Clear();
                for (int s = 1; s <= 2; s++)
                    session.PendingEquipResonances.Remove((memory.Id, s));
                return;
            }

            List<ResonanceInfo> list = [];
            (int Slot, MetaResonanceSpec? Spec)[] specs = [(1, top), (2, bot)];
            foreach ((int slot, MetaResonanceSpec? spec) in specs)
            {
                memory.UnconfirmedResonanceInfo.RemoveAll(info => info.Slot == slot);
                session.PendingEquipResonances.Remove((memory.Id, slot));
                if (spec is null || spec.Id <= 0)
                    continue;
                EquipResonanceType? resolvedType = null;
                if (spec.Type == (int)EquipResonanceType.Attrib)
                {
                    int pool = er.AttribPoolId.ElementAtOrDefault(slot - 1);
                    if (pool > 0 && attribPools.Any(entry => entry.PoolId == pool && entry.Id == spec.Id))
                        resolvedType = EquipResonanceType.Attrib;
                }
                else if (spec.Type == (int)EquipResonanceType.CharacterSkill)
                {
                    int pool = er.CharacterSkillPoolId.ElementAtOrDefault(slot - 1);
                    if (pool > 0 && EquipModule.CharacterOwnsResonanceSkill(charSkillRow, pool, spec.Id, cskillPools, cskillGroups))
                        resolvedType = EquipResonanceType.CharacterSkill;
                }

                if (resolvedType is null)
                    continue;
                list.Add(new ResonanceInfo
                {
                    Slot = slot,
                    Type = resolvedType.Value,
                    CharacterId = characterId,
                    TemplateId = spec.Id
                });
            }
            memory.ResonanceInfo = list;
        }
    }
}
