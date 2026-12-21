using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Commands;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.fashion;
using AscNet.Table.V2.share.item;
using AscNet.Table.V2.share.partner;
using AscNet.Table.V2.share.player;

namespace AscNet.Test;

internal static partial class Program
{
    // --account-command-only: /account all|build|presets with GrayRavens meta builds, resonances, overrun, hypertune, CUBs, coatings, currencies and skill cap invariants.
    private static void ValidateAccountCommandCompatibility()
    {
        CommandFactory.commands.Clear();
        CommandFactory.LoadCommands();
        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForBiancaCompatibility(out _, out _, out _, out _);

        const long uid = 99_991;
        const uint pyroathId = 1021006; // Lucia: Pyroath
        const uint epitaphId = 1081004; // Watanabe: Epitaph
        AscNet.Common.Database.Character roster = CreateDrawCompatibilityCharacter(uid);
        roster.Partners = [];
        AscNet.Common.Database.Player player = CreateDrawCompatibilityPlayer(uid);
        player.PlayerData.Level = 1;
        Inventory inventory = CreateDrawCompatibilityInventory(uid, []);
        using LoopbackSessionHarness h = new(roster, player, inventory, "account-command");
        h.Session.stage = CreateLoginAccountCompatibilityStage(uid);

        string Run(params string[] args)
        {
            try { CommandFactory.CreateCommand("account", h.Session, args)!.Execute(); return string.Empty; }
            catch (CommandMessageCallbackException message) { return message.Message; }
        }

        // 1. /account presets lists GrayRavens preset tags for Pyroath
        string presetsMsg = Run("presets", pyroathId.ToString());
        AssertEqual(true, presetsMsg.Contains("[endgame]", StringComparison.OrdinalIgnoreCase), $"presets lists endgame ({presetsMsg})");
        AssertEqual(true, presetsMsg.Contains("[ppc]", StringComparison.OrdinalIgnoreCase), $"presets lists ppc ({presetsMsg})");

        // 2. /account all (default endgame)
        string allMsg = Run("all");
        AssertEqual(true, allMsg.Contains("Account maxed", StringComparison.OrdinalIgnoreCase), $"/account all message ({allMsg})");

        // Commandant level maxed
        int maxPlayerLv = TableReaderV2.Parse<PlayerTable>().Max(x => x.Level);
        AssertEqual((long)maxPlayerLv, player.PlayerData.Level, "commandant level maxed");

        // Core currencies topped up to authoritative Item.tsv / MoneyItemMaxCount caps (NOT 999)
        Dictionary<int, ItemTable> itemTables = TableReaderV2.Parse<ItemTable>().ToDictionary(x => x.Id);
        foreach (int id in new[] { Inventory.Coin, Inventory.FreeGem, Inventory.ActionPoint, Inventory.HongKa, Inventory.SkillPoint, 50005, 50006, 50009, 62738 })
        {
            Item? item = inventory.Items.FirstOrDefault(x => x.Id == id);
            long expected = Inventory.GetMaxCount(itemTables[id]);
            AssertEqual(true, item is not null && item.Count == expected && expected > 999, $"currency {id} topped up to {expected} (got {item?.Count})");
        }

        // All ownable constructs unlocked
        List<int> ownableIds = TableReaderV2.Parse<CharacterTable>()
            .Where(c => AscNet.Common.Database.Character.IsOwnableCharacter((uint)c.Id))
            .Select(c => c.Id)
            .ToList();
        AssertEqual(true, ownableIds.All(id => roster.Characters.Any(c => c.Id == (uint)id)), $"all {ownableIds.Count} ownable constructs owned");

        // Coatings unlocked
        AssertEqual(true, roster.Fashions.Count > 0, "character fashions unlocked");
        AssertEqual(true, roster.WeaponFashions.Count > 0, "weapon fashions unlocked");
        int sampleFashionCount = TableReaderV2.Parse<FashionTable>().Count(f => f.CharacterId == (int)pyroathId);
        AssertEqual(true, roster.Fashions.Count(f => TableReaderV2.Parse<FashionTable>().Any(t => t.Id == f.Id && t.CharacterId == (int)pyroathId)) >= sampleFashionCount,
            "all Pyroath coatings unlocked");

        // Pyroath endgame gear: sig weapon 2476001, 3 resonances, overrun suit Cottie (1606), Heraclitus x4 / Cottie x2, hypertuned
        EquipData? pyroWeapon = roster.Equips.Find(e => e.CharacterId == (int)pyroathId && AscNet.Common.Database.Character.ResolveEquipTemplate(e.TemplateId)?.Site == 0);
        AssertEqual(true, pyroWeapon is not null && pyroWeapon.TemplateId == 2476001, $"Pyroath sig weapon 2476001 (got {pyroWeapon?.TemplateId})");
        AssertEqual(3, pyroWeapon!.ResonanceInfo.Count, "Pyroath weapon has 3 resonances");
        AssertEqual(true, pyroWeapon.ResonanceInfo.All(r => r.Type == EquipResonanceType.WeaponSkill), "Pyroath weapon resonances are WeaponSkill");
        AssertEqual(true, pyroWeapon.WeaponOverrunData.Level > 0, "Pyroath weapon overrun level raised");
        AssertEqual(1606, pyroWeapon.WeaponOverrunData.ChoseSuit, "Pyroath endgame harmony suit Cottie (1606)");

        List<EquipData> pyroMems = roster.Equips.Where(e => e.CharacterId == (int)pyroathId && AscNet.Common.Database.Character.ResolveEquipTemplate(e.TemplateId)?.Site > 0)
            .OrderBy(e => AscNet.Common.Database.Character.ResolveEquipTemplate(e.TemplateId)!.Site).ToList();
        AssertEqual(6, pyroMems.Count, "Pyroath wears 6 memories");
        AssertEqual(true, pyroMems.All(m => m.ResonanceInfo.Count == 2), "all 6 Pyroath memories have 2 resonances");
        AssertEqual(true, pyroMems.All(m => m.AwakeSlotList.Count >= 2), "all 6 Pyroath memories are hypertuned");

        // CUB equipped, maxed, and main skill normalized for carrier's element (Pyroath = Fire)
        PartnerData? pyroCub = roster.Partners!.Find(p => p.CharacterId == (int)pyroathId);
        AssertEqual(16240000, pyroCub?.TemplateId, "Pyroath recommended CUB equipped");
        PartnerSkillData? pyroCubMain = pyroCub!.SkillList.Find(s => s.Type == 1);
        int defaultMainSkill = TableReaderV2.Parse<PartnerMainSkillGroupTable>()
            .First(g => g.Id == TableReaderV2.Parse<PartnerSkillTable>().First(s => s.PartnerId == 16240000).DefaultMainSkillGroupId)
            .SkillId.First(id => id > 0);
        int carrierElement = TableReaderV2.Parse<CharacterTable>().First(c => c.Id == (int)pyroathId).Element;
        PartnerMainSkillGroupTable? pyroMainGroup = TableReaderV2.Parse<PartnerMainSkillGroupTable>()
            .FirstOrDefault(g => g.SkillId.Contains(pyroCubMain!.Id));
        AssertEqual(true, pyroCubMain is not null && pyroMainGroup is not null && (pyroMainGroup.SkillId.Count == 1 || pyroCubMain.Id != defaultMainSkill || carrierElement == 1),
            $"Pyroath CUB main skill normalized for element {carrierElement} (got {pyroCubMain?.Id})");

        // Every construct's skills are strictly <= EffectiveSkillCap
        foreach (CharacterData ch in roster.Characters)
        {
            IReadOnlyDictionary<int, int> plus = FightModule.BuildCharacterSkillPlus(h.Session, ch);
            foreach (CharacterSkill skill in ch.SkillList)
            {
                int cap = Math.Max(1, AscNet.Common.Database.Character.EffectiveSkillCap(roster.Equips, ch, (int)skill.Id, plus));
                AssertEqual(true, skill.Level <= cap, $"char {ch.Id} skill {skill.Id} level {skill.Level} <= cap {cap}");
            }
        }

        // Distinct second character check (Epitaph Tank endgame: Fire Domain Deconstruction 508, Alphonse/Cottie)
        EquipData? epiWeapon = roster.Equips.Find(e => e.CharacterId == (int)epitaphId && AscNet.Common.Database.Character.ResolveEquipTemplate(e.TemplateId)?.Site == 0);
        AssertEqual(true, epiWeapon is not null && epiWeapon.ResonanceInfo.Any(r => r.TemplateId == 508), "Epitaph weapon has Fire Domain Deconstruction 508");

        // 3. /account build <pyroathId> ppc -> distinct output (Shakespeare 1602 harmony + memories 3016002/3036002)
        string ppcMsg = Run("build", pyroathId.ToString(), "ppc");
        AssertEqual(true, ppcMsg.Contains("[ppc]", StringComparison.OrdinalIgnoreCase), $"ppc preset applied ({ppcMsg})");
        EquipData pyroWeaponPpc = roster.Equips.First(e => e.CharacterId == (int)pyroathId && AscNet.Common.Database.Character.ResolveEquipTemplate(e.TemplateId)?.Site == 0);
        AssertEqual(1602, pyroWeaponPpc.WeaponOverrunData.ChoseSuit, "Pyroath ppc harmony suit Shakespeare (1602)");
        AssertEqual(true, roster.Equips.Any(e => e.CharacterId == (int)pyroathId && e.TemplateId == 3016002), "Pyroath ppc wears Shakespeare slot 1");

        // 4. Fallback when requested preset doesn't exist on a character (e.g. Pyroath has no 'support' preset)
        string fallbackMsg = Run("build", pyroathId.ToString(), "support");
        AssertEqual(true, fallbackMsg.Contains("[endgame]", StringComparison.OrdinalIgnoreCase), $"missing preset falls back to endgame ({fallbackMsg})");
        AssertEqual(1606, pyroWeaponPpc.WeaponOverrunData.ChoseSuit, "fallback restored endgame harmony suit Cottie (1606)");

        // 5. Idempotency + stale unconfirmed/pending resonance cleanup
        EquipData pyroSlot1 = roster.Equips.First(e => e.CharacterId == (int)pyroathId && AscNet.Common.Database.Character.ResolveEquipTemplate(e.TemplateId)?.Site == 1);
        pyroSlot1.UnconfirmedResonanceInfo.Add(new ResonanceInfo { Slot = 1, Type = EquipResonanceType.Attrib, CharacterId = (int)pyroathId, TemplateId = 30 });
        h.Session.PendingEquipResonances[(pyroSlot1.Id, 1)] = new ResonanceInfo { Slot = 1, Type = EquipResonanceType.Attrib, CharacterId = (int)pyroathId, TemplateId = 30 };
        int equipCountBefore = roster.Equips.Count;
        int partnerCountBefore = roster.Partners!.Count;
        Run("all");
        AssertEqual(equipCountBefore, roster.Equips.Count, "/account all idempotent equip count");
        AssertEqual(partnerCountBefore, roster.Partners!.Count, "/account all idempotent partner count");
        AssertEqual(0, pyroSlot1.UnconfirmedResonanceInfo.Count, "stale UnconfirmedResonanceInfo cleared");
        AssertEqual(false, h.Session.PendingEquipResonances.ContainsKey((pyroSlot1.Id, 1)), "stale PendingEquipResonances cleared");

        // 6. Invalid argument rejections
        AssertEqual(true, Run("all", "1021006").Contains("Unknown preset tag", StringComparison.OrdinalIgnoreCase), "reject numeric arg to /account all");
        AssertEqual(true, Run("build", "ppc").Contains("Usage:", StringComparison.OrdinalIgnoreCase), "reject preset without character to /account build");
        AssertEqual(true, Run("presets", "all").Contains("Usage:", StringComparison.OrdinalIgnoreCase), "reject 'all' to /account presets");

        // 7. /account build also maxes rank (SS -> SSS+), level, grade, trust, liberation, gear & already-owned CUB
        const uint kurumiId = 1411003; // Kurumi Tokisaki
        CharacterData kurumiAfterAll = roster.Characters.First(c => c.Id == kurumiId);
        AssertEqual(6, kurumiAfterAll.Quality, "Kurumi SSS+ (Quality 6) after /account all");
        kurumiAfterAll.Quality = 4; // SS
        kurumiAfterAll.Level = 1;
        kurumiAfterAll.Grade = 1;
        kurumiAfterAll.TrustLv = 1;
        PartnerData? ownedCub = roster.Partners!.Find(p => p.CharacterId == (int)kurumiId) ?? pyroCub;
        int origCubLevel = ownedCub!.Level;
        int origCubQuality = ownedCub.Quality;
        int origCubSkill0 = ownedCub.SkillList[0].Level;
        ownedCub.Level = 1;
        ownedCub.Quality = 1;
        ownedCub.SkillList[0].Level = 1;
        Run("build", (ownedCub.CharacterId == (int)kurumiId ? kurumiId : pyroathId).ToString());
        if (ownedCub.CharacterId != (int)kurumiId)
            Run("build", kurumiId.ToString());
        AssertEqual(6, kurumiAfterAll.Quality, "Kurumi upgraded SS -> SSS+ (Quality 6) by /account build");
        AssertEqual(80, kurumiAfterAll.Level, "Kurumi maxed to Level 80 by /account build");
        AssertEqual(origCubLevel, ownedCub.Level, "already-owned CUB level maxed by /account build");
        AssertEqual(origCubQuality, ownedCub.Quality, "already-owned CUB quality maxed by /account build");
        AssertEqual(origCubSkill0, ownedCub.SkillList[0].Level, "already-owned CUB skill maxed by /account build");
        Console.WriteLine("Account command compatibility tests passed.");
    }
}
