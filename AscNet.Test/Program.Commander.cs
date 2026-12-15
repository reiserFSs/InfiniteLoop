using AscNet.Common.Database;
using AscNet.Common.Database.Models;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.commander;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace AscNet.Test;

internal partial class Program
{
    /// <summary>
    /// 7.0.0 Commander Progression (xcommander): wire schemas, initial data, RewardType=38 grants & level/peak/supply pushes,
    /// skill unlocks (base condition + bonus level), module upgrades, peak allocation & reset/refund invariants, error boundaries,
    /// attribute derivation, per-player isolation, and real MongoDB + BSON reload persistence.
    /// </summary>
    private static void ValidateCommanderCompatibility()
    {
        const long playerIdA = 70_201;
        const long playerIdB = 70_202;

        // 1. Named-key MessagePack wire schemas matching xcommander Lua consumers.
        AssertMailNamedMapKeys(new BigWorldCommanderPeakData(),
            ["VersionId", "PeakLevel", "PeakExp", "TotalPoints", "UsedPoints", "ModuleLevels"],
            "BigWorldCommanderPeakData");
        AssertMailNamedMapKeys(new BigWorldCommanderData(),
            ["BaseLevel", "BaseExp", "UnlockedSkills", "CurVersionId", "PeakDataList", "SupplyByVersion"],
            "BigWorldCommanderData");
        AssertMailNamedMapKeys(new CommanderDataRequest(), [], "CommanderDataRequest");
        AssertMailNamedMapKeys(new CommanderDataResponse(), ["Code", "CommanderData"], "CommanderDataResponse");
        AssertMailNamedMapKeys(new CommanderUnlockSkillRequest(), ["SkillId"], "CommanderUnlockSkillRequest");
        AssertMailNamedMapKeys(new CommanderUnlockSkillResponse(), ["Code", "UnlockedSkills"], "CommanderUnlockSkillResponse");
        AssertMailNamedMapKeys(new CommanderModuleUpRequest(), ["VersionId", "ModuleId", "TargetLevel"], "CommanderModuleUpRequest");
        AssertMailNamedMapKeys(new CommanderModuleUpResponse(), ["Code", "PeakData"], "CommanderModuleUpResponse");
        AssertMailNamedMapKeys(new CommanderAllocatePeakRequest(), ["VersionId", "ModuleLevels"], "CommanderAllocatePeakRequest");
        AssertMailNamedMapKeys(new CommanderAllocatePeakResponse(), ["Code", "PeakData"], "CommanderAllocatePeakResponse");
        AssertMailNamedMapKeys(new CommanderModuleResetRequest(), ["VersionId"], "CommanderModuleResetRequest");
        AssertMailNamedMapKeys(new CommanderModuleResetResponse(), ["Code", "PeakData"], "CommanderModuleResetResponse");
        AssertMailNamedMapKeys(new NotifyCommanderLevelUpdate(),
            ["BaseLevel", "BaseExp", "VersionId", "Supply", "UnlockedSkills", "PeakData", "BaseLevelUp", "AutoUnlockedSkills"],
            "NotifyCommanderLevelUpdate");
        AssertMailNamedMapKeys(new NotifyCommanderSkillUnlocked(),
            ["SkillId", "UnlockedSkills"],
            "NotifyCommanderSkillUnlocked");

        // 2. Authoritative table sanity (all expectations derived from TSV tables).
        List<CommanderBaseLevelTable> baseLevels = TableReaderV2.Parse<CommanderBaseLevelTable>().OrderBy(r => r.Level).ToList();
        List<CommanderPeakLevelTable> peakLevels = TableReaderV2.Parse<CommanderPeakLevelTable>().OrderBy(r => r.PeakLevel).ToList();
        List<CommanderModuleTable> modules = TableReaderV2.Parse<CommanderModuleTable>().ToList();
        List<CommanderBaseSkillUnlockTable> baseSkillUnlocks = TableReaderV2.Parse<CommanderBaseSkillUnlockTable>().ToList();
        List<CommanderItemTable> items = TableReaderV2.Parse<CommanderItemTable>().ToList();

        AssertEqual(true, baseLevels.Count >= 15, "CommanderBaseLevel rows loaded");
        AssertEqual(true, peakLevels.Count >= 11, "CommanderPeakLevel rows loaded");
        AssertEqual(true, modules.Count >= 18, "CommanderModule rows loaded");
        AssertEqual(true, baseSkillUnlocks.Count >= 8, "CommanderBaseSkillUnlock rows loaded");
        AssertEqual(3, items.Count, "CommanderItem rows loaded");

        int curVersionId = peakLevels.Max(r => r.VersionId);
        List<CommanderPeakLevelTable> versionPeaks = peakLevels.Where(r => r.VersionId == curVersionId).OrderBy(r => r.PeakLevel).ToList();
        int maxBaseLevel = baseLevels[^1].Level;
        int maxPeakLevel = versionPeaks[^1].PeakLevel;
        int initialPeakPoints = versionPeaks.Where(r => r.PeakLevel == 0).Sum(r => r.AddPoints);
        int maxPeakPoints = versionPeaks.Sum(r => r.AddPoints);

        List<int> versionModuleIds = modules.Where(r => r.VersionId == curVersionId).Select(r => r.ModuleId).Distinct().OrderBy(id => id).ToList();
        AssertEqual(true, versionModuleIds.Count >= 3, "at least 3 commander modules in current version");
        int moduleA = versionModuleIds[0];
        int moduleB = versionModuleIds[1];
        int moduleC = versionModuleIds[2];
        int moduleAMax = modules.Where(r => r.VersionId == curVersionId && r.ModuleId == moduleA).Max(r => r.Level);

        int baseExpItemId = items.Single(i => i.Type == 1).Id;
        int peakExpItemId = items.Single(i => i.Type == 2).Id;
        int supplyItemId = items.Single(i => i.Type == 3).Id;

        List<int> defaultSkills = baseSkillUnlocks.Where(r => r.Condition == 0).Select(r => r.Id).OrderBy(id => id).ToList();
        CommanderBaseSkillUnlockTable gatedSkillRow = baseSkillUnlocks.Single(r => r.Condition > 0);
        CommanderBaseLevelTable firstSkillLevel = baseLevels.First(r => r.UnlockSkillIds is { Count: > 0 } && r.UnlockSkillIds.Any(id => id > 0));
        CommanderBaseLevelTable secondSkillLevel = baseLevels.First(r => r.Level > firstSkillLevel.Level && r.UnlockSkillIds is { Count: > 0 } && r.UnlockSkillIds.Any(id => id > 0));
        int lockedBonusSkillId = secondSkillLevel.UnlockSkillIds.First(id => id > 0);

        // Clean any leftover test documents in the isolated test DB.
        CommanderData.DeleteForPlayerId(playerIdA);
        CommanderData.DeleteForPlayerId(playerIdB);

        try
        {
            Player playerA = CreateDrawCompatibilityPlayer(playerIdA);
            Player playerB = CreateDrawCompatibilityPlayer(playerIdB);

            using LoopbackSessionHarness harnessA = new(CreateDrawCompatibilityCharacter(playerIdA), playerA,
                CreateDrawCompatibilityInventory(playerIdA, []), "commander-a");
            using LoopbackSessionHarness harnessB = new(CreateDrawCompatibilityCharacter(playerIdB), playerB,
                CreateDrawCompatibilityInventory(playerIdB, []), "commander-b");

            int packetId = 70_200_000;
            T Call<T>(LoopbackSessionHarness harness, string name, object request) where T : class
            {
                InvokeRegisteredRequestHandler(name + "Request", harness.Session, ++packetId, request);
                return ReadResponsePayload<T>(harness, packetId, name + "Response", name, maxPacketsToRead: 16);
            }

            TPush ReadPush<TPush>(LoopbackSessionHarness harness, string expectedName)
            {
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    Packet pkt = harness.ReadPacket($"Commander push {expectedName}");
                    if (pkt.Type != Packet.ContentType.Push)
                        continue;
                    Packet.Push push = MessagePackSerializer.Deserialize<Packet.Push>(pkt.Content);
                    if (push.Name == expectedName)
                        return MessagePackSerializer.Deserialize<TPush>(push.Content);
                }
                throw new InvalidDataException($"Expected push {expectedName} was not received.");
            }

            // 3. Initial CommanderDataRequest returns table-derived defaults & persists to MongoDB.
            CommanderModule.SendLoginNotify(harnessA.Session); // No-op verified against XCommanderAgency:InitRpc
            CommanderDataResponse initResp = Call<CommanderDataResponse>(harnessA, "CommanderData", new CommanderDataRequest());
            AssertEqual(0, initResp.Code, "initial CommanderDataRequest code");
            AssertEqual(true, initResp.CommanderData is not null, "initial CommanderData non-null");
            BigWorldCommanderData initData = initResp.CommanderData!;
            AssertEqual(baseLevels[0].Level, initData.BaseLevel, "initial BaseLevel");
            AssertEqual(0L, initData.BaseExp, "initial BaseExp");
            AssertEqual(curVersionId, initData.CurVersionId, "initial CurVersionId");
            AssertEqual(true, initData.UnlockedSkills.SequenceEqual(defaultSkills), "initial default unlocked skills");
            AssertEqual(1, initData.PeakDataList.Count, "initial PeakDataList count");
            AssertEqual(curVersionId, initData.PeakDataList[0].VersionId, "initial PeakData VersionId");
            AssertEqual(0, initData.PeakDataList[0].PeakLevel, "initial PeakLevel");
            AssertEqual(0L, initData.PeakDataList[0].PeakExp, "initial PeakExp");
            AssertEqual(initialPeakPoints, initData.PeakDataList[0].TotalPoints, "initial TotalPoints from PeakLevel=0");
            AssertEqual(0, initData.PeakDataList[0].UsedPoints, "initial UsedPoints");
            AssertEqual(0, initData.PeakDataList[0].ModuleLevels.Count, "initial ModuleLevels empty");
            AssertEqual(0, initData.SupplyByVersion[curVersionId], "initial SupplyByVersion");

            // 4. Rejections before progression.
            AssertEqual(CommanderModule.CodeModuleNoneToReset,
                Call<CommanderModuleResetResponse>(harnessA, "CommanderModuleReset",
                    new CommanderModuleResetRequest { VersionId = curVersionId }).Code,
                "reset when nothing allocated rejected");
            AssertEqual(CommanderModule.CodeVersionCfgNotExist,
                Call<CommanderModuleUpResponse>(harnessA, "CommanderModuleUp",
                    new CommanderModuleUpRequest { VersionId = 99999, ModuleId = moduleA, TargetLevel = 1 }).Code,
                "unknown version on ModuleUp rejected");
            AssertEqual(CommanderModule.CodeVersionCfgNotExist,
                Call<CommanderAllocatePeakResponse>(harnessA, "CommanderAllocatePeak",
                    new CommanderAllocatePeakRequest { VersionId = 99999, ModuleLevels = new() { [moduleA] = 1 } }).Code,
                "unknown version on AllocatePeak rejected");
            AssertEqual(CommanderModule.CodeVersionCfgNotExist,
                Call<CommanderModuleResetResponse>(harnessA, "CommanderModuleReset",
                    new CommanderModuleResetRequest { VersionId = 99999 }).Code,
                "unknown version on Reset rejected");
            AssertEqual(CommanderModule.CodeModuleCfgNotExist,
                Call<CommanderModuleUpResponse>(harnessA, "CommanderModuleUp",
                    new CommanderModuleUpRequest { VersionId = curVersionId, ModuleId = 99999, TargetLevel = 1 }).Code,
                "unknown module on ModuleUp rejected");
            AssertEqual(CommanderModule.CodeModuleCfgNotExist,
                Call<CommanderAllocatePeakResponse>(harnessA, "CommanderAllocatePeak",
                    new CommanderAllocatePeakRequest { VersionId = curVersionId, ModuleLevels = new() { [99999] = 1 } }).Code,
                "unknown module on AllocatePeak rejected");
            AssertEqual(CommanderModule.CodeModuleLevelInvalid,
                Call<CommanderModuleUpResponse>(harnessA, "CommanderModuleUp",
                    new CommanderModuleUpRequest { VersionId = curVersionId, ModuleId = moduleA, TargetLevel = 0 }).Code,
                "non-increasing TargetLevel rejected");
            AssertEqual(CommanderModule.CodeModuleLevelInvalid,
                Call<CommanderModuleUpResponse>(harnessA, "CommanderModuleUp",
                    new CommanderModuleUpRequest { VersionId = curVersionId, ModuleId = moduleA, TargetLevel = moduleAMax + 1 }).Code,
                "TargetLevel above max rejected");
            AssertEqual(CommanderModule.CodePeakPointNotEnough,
                Call<CommanderModuleUpResponse>(harnessA, "CommanderModuleUp",
                    new CommanderModuleUpRequest { VersionId = curVersionId, ModuleId = moduleA, TargetLevel = initialPeakPoints + 1 }).Code,
                "insufficient points on ModuleUp rejected");
            AssertEqual(CommanderModule.CodeSkillCannotUnlock,
                Call<CommanderUnlockSkillResponse>(harnessA, "CommanderUnlockSkill",
                    new CommanderUnlockSkillRequest { SkillId = 999999 }).Code,
                "unknown skill rejected");
            AssertEqual(CommanderModule.CodeSkillAlreadyUnlock,
                Call<CommanderUnlockSkillResponse>(harnessA, "CommanderUnlockSkill",
                    new CommanderUnlockSkillRequest { SkillId = defaultSkills[0] }).Code,
                "already unlocked skill rejected");
            AssertEqual(CommanderModule.CodeLevelNotEnough,
                Call<CommanderUnlockSkillResponse>(harnessA, "CommanderUnlockSkill",
                    new CommanderUnlockSkillRequest { SkillId = lockedBonusSkillId }).Code,
                "bonus skill below required base level rejected");
            AssertEqual(CommanderModule.CodeSkillCannotUnlock,
                Call<CommanderUnlockSkillResponse>(harnessA, "CommanderUnlockSkill",
                    new CommanderUnlockSkillRequest { SkillId = gatedSkillRow.Id }).Code,
                "conditional active skill rejected before quest objective done");

            // 5. GrantCommanderItem (RewardType=38): invalid args, BaseExp partial & multi-level-up + auto-unlock, PeakExp, Supply.
            AssertEqual(false, CommanderModule.GrantCommanderItem(harnessA.Session, 999999, 100), "unknown commander item ignored");
            AssertEqual(false, CommanderModule.GrantCommanderItem(harnessA.Session, baseExpItemId, 0), "zero count ignored");
            AssertEqual(false, CommanderModule.GrantCommanderItem(harnessA.Session, baseExpItemId, -5), "negative count ignored");

            int expToLv2 = baseLevels.Single(r => r.Level == 2).UpExp;
            int partialExp = expToLv2 - 10;
            AssertEqual(true, CommanderModule.GrantCommanderItem(harnessA.Session, baseExpItemId, partialExp), "grant partial base exp");
            NotifyCommanderLevelUpdate partialPush = ReadPush<NotifyCommanderLevelUpdate>(harnessA, nameof(NotifyCommanderLevelUpdate));
            AssertEqual(1, partialPush.BaseLevel, "partial exp keeps BaseLevel 1");
            AssertEqual((long)partialExp, partialPush.BaseExp, "partial exp recorded");
            AssertEqual(false, partialPush.BaseLevelUp, "partial exp BaseLevelUp=false");
            AssertEqual(0, partialPush.AutoUnlockedSkills?.Count ?? 0, "partial exp auto-unlocks nothing");

            int expToFirstSkillLevel = baseLevels.Where(r => r.Level >= 2 && r.Level <= firstSkillLevel.Level).Sum(r => r.UpExp);
            int remainingToFirstSkill = expToFirstSkillLevel - partialExp;
            AssertEqual(true, CommanderModule.GrantCommanderItem(harnessA.Session, baseExpItemId, remainingToFirstSkill), "grant multi-level base exp");
            NotifyCommanderLevelUpdate levelUpPush = ReadPush<NotifyCommanderLevelUpdate>(harnessA, nameof(NotifyCommanderLevelUpdate));
            AssertEqual(firstSkillLevel.Level, levelUpPush.BaseLevel, "multi-level base jump reached target level");
            AssertEqual((long)expToFirstSkillLevel, levelUpPush.BaseExp, "cumulative BaseExp matches table");
            AssertEqual(true, levelUpPush.BaseLevelUp, "BaseLevelUp=true on level-up");
            List<int> expectedAutoUnlocked = firstSkillLevel.UnlockSkillIds.Where(id => id > 0).OrderBy(id => id).ToList();
            AssertEqual(true, (levelUpPush.AutoUnlockedSkills ?? []).SequenceEqual(expectedAutoUnlocked), "AutoUnlockedSkills matches table");
            foreach (int skillId in expectedAutoUnlocked)
                AssertEqual(true, levelUpPush.UnlockedSkills?.Contains(skillId) == true, $"UnlockedSkills contains auto-unlocked {skillId}");

            // Attribute derivation distinguishes Lv1 (playerB) vs Lv4 (playerA).
            CommanderData loadedLv1 = CommanderModule.LoadOrCreateData(playerB);
            CommanderData loadedLv4 = CommanderModule.LoadOrCreateData(playerA);
            Dictionary<string, int> attrLv1 = CommanderModule.ComputeCommanderAttributes(loadedLv1);
            Dictionary<string, int> attrLv4 = CommanderModule.ComputeCommanderAttributes(loadedLv4);
            AssertEqual(0, attrLv1.GetValueOrDefault("Life", 0), "Lv1 AttrId=0 adds 0 Life");
            AssertEqual(true, attrLv4.GetValueOrDefault("Life", 0) > 0, "Lv4 cumulative Life > 0");
            AssertEqual(true, attrLv4.GetValueOrDefault("Attack", 0) > 0, "Lv4 cumulative Attack > 0");

            // Grant PeakExp through PeakLevel 5 (6 points total: 1 initial + 5 levels).
            int expToPeak5 = versionPeaks.Where(r => r.PeakLevel >= 1 && r.PeakLevel <= 5).Sum(r => r.UpExp);
            int expectedPointsAtPeak5 = versionPeaks.Where(r => r.PeakLevel <= 5).Sum(r => r.AddPoints);
            AssertEqual(true, CommanderModule.GrantCommanderItem(harnessA.Session, peakExpItemId, expToPeak5), "grant peak exp to Lv5");
            NotifyCommanderLevelUpdate peakPush = ReadPush<NotifyCommanderLevelUpdate>(harnessA, nameof(NotifyCommanderLevelUpdate));
            AssertEqual(false, peakPush.BaseLevelUp, "peak exp grant does not set BaseLevelUp");
            AssertEqual(5, peakPush.PeakData!.PeakLevel, "PeakLevel advanced to 5");
            AssertEqual((long)expToPeak5, peakPush.PeakData.PeakExp, "PeakExp matches cumulative table sum");
            AssertEqual(expectedPointsAtPeak5, peakPush.PeakData.TotalPoints, "TotalPoints matches cumulative AddPoints");

            // Grant Supply twice and verify accumulation.
            AssertEqual(true, CommanderModule.GrantCommanderItem(harnessA.Session, supplyItemId, 150), "grant supply 150");
            NotifyCommanderLevelUpdate supplyPush1 = ReadPush<NotifyCommanderLevelUpdate>(harnessA, nameof(NotifyCommanderLevelUpdate));
            AssertEqual(150, supplyPush1.Supply, "supply push 1 = 150");
            AssertEqual(true, CommanderModule.GrantCommanderItem(harnessA.Session, supplyItemId, 250), "grant supply 250");
            NotifyCommanderLevelUpdate supplyPush2 = ReadPush<NotifyCommanderLevelUpdate>(harnessA, nameof(NotifyCommanderLevelUpdate));
            AssertEqual(400, supplyPush2.Supply, "supply push 2 = 400");

            // 6. Conditional active skill unlock (Condition 861141 -> quest objective from ConditionTable) + NotifyCommanderSkillUnlocked.
            var skillCond861141 = TableReaderV2.Parse<AscNet.Table.V2.share.condition.ConditionTable>()
                .Single(row => row.Id == 861141);
            int skillCondQuestId = skillCond861141.Params[0];
            int skillCondObjectiveId = skillCond861141.Params[1];
            playerA.BigWorldState.QuestData.ActiveQuests[skillCondQuestId] = new Theatre5DlcQuest
            {
                QuestId = skillCondQuestId,
                DynamicData = new Theatre5DlcQuestDynamicData
                {
                    QuestState = 2,
                    FinishedObjectiveIds = [skillCondObjectiveId]
                }
            };
            CommanderUnlockSkillResponse unlockResp = Call<CommanderUnlockSkillResponse>(harnessA, "CommanderUnlockSkill",
                new CommanderUnlockSkillRequest { SkillId = gatedSkillRow.Id });
            AssertEqual(0, unlockResp.Code, "conditional skill unlocked after quest objective finished");
            AssertEqual(true, unlockResp.UnlockedSkills.Contains(gatedSkillRow.Id), "UnlockedSkills contains newly unlocked skill");
            AssertEqual(CommanderModule.CodeSkillAlreadyUnlock,
                Call<CommanderUnlockSkillResponse>(harnessA, "CommanderUnlockSkill",
                    new CommanderUnlockSkillRequest { SkillId = gatedSkillRow.Id }).Code,
                "repeat unlock rejected");

            // Server-driven UnlockSkillAndNotify push verified on playerB (with finished quest 700101).
            playerB.BigWorldState.QuestData.FinishedQuests.Add(700101);
            AssertEqual(true, CommanderModule.UnlockSkillAndNotify(harnessB.Session, gatedSkillRow.Id), "UnlockSkillAndNotify succeeds on playerB");
            NotifyCommanderSkillUnlocked skillPush = ReadPush<NotifyCommanderSkillUnlocked>(harnessB, nameof(NotifyCommanderSkillUnlocked));
            AssertEqual(gatedSkillRow.Id, skillPush.SkillId, "skill unlock push SkillId");
            AssertEqual(true, skillPush.UnlockedSkills.Contains(gatedSkillRow.Id), "skill unlock push includes skill");

            // 7. Module upgrades (single step, multi-step, max cap), AllocatePeak (distinct layouts, null table, over-budget), Reset/Refund invariants.
            CommanderModuleUpResponse up1 = Call<CommanderModuleUpResponse>(harnessA, "CommanderModuleUp",
                new CommanderModuleUpRequest { VersionId = curVersionId, ModuleId = moduleA, TargetLevel = 1 });
            AssertEqual(0, up1.Code, "ModuleUp 0->1 succeeds");
            AssertEqual(1, up1.PeakData!.ModuleLevels[moduleA], "moduleA at Lv1");
            AssertEqual(1, up1.PeakData.UsedPoints, "UsedPoints = 1");

            CommanderModuleUpResponse up3 = Call<CommanderModuleUpResponse>(harnessA, "CommanderModuleUp",
                new CommanderModuleUpRequest { VersionId = curVersionId, ModuleId = moduleA, TargetLevel = 3 });
            AssertEqual(0, up3.Code, "ModuleUp 1->3 multi-step succeeds");
            AssertEqual(3, up3.PeakData!.ModuleLevels[moduleA], "moduleA at Lv3");
            AssertEqual(3, up3.PeakData.UsedPoints, "UsedPoints = 3");

            CommanderModuleUpResponse upMax = Call<CommanderModuleUpResponse>(harnessA, "CommanderModuleUp",
                new CommanderModuleUpRequest { VersionId = curVersionId, ModuleId = moduleA, TargetLevel = moduleAMax });
            AssertEqual(0, upMax.Code, "ModuleUp 3->max succeeds");
            AssertEqual(moduleAMax, upMax.PeakData!.ModuleLevels[moduleA], "moduleA at max level");
            AssertEqual(moduleAMax, upMax.PeakData.UsedPoints, "UsedPoints = moduleAMax");

            AssertEqual(CommanderModule.CodeModuleLevelMax,
                Call<CommanderModuleUpResponse>(harnessA, "CommanderModuleUp",
                    new CommanderModuleUpRequest { VersionId = curVersionId, ModuleId = moduleA, TargetLevel = moduleAMax }).Code,
                "ModuleUp on already-max module rejected with CodeModuleLevelMax");

            // AllocatePeak: distinct layout #1 using all 6 points.
            CommanderAllocatePeakResponse alloc1 = Call<CommanderAllocatePeakResponse>(harnessA, "CommanderAllocatePeak",
                new CommanderAllocatePeakRequest
                {
                    VersionId = curVersionId,
                    ModuleLevels = new Dictionary<int, int> { [moduleA] = 2, [moduleB] = 3, [moduleC] = 1 }
                });
            AssertEqual(0, alloc1.Code, "AllocatePeak layout 1 succeeds");
            AssertEqual(6, alloc1.PeakData!.UsedPoints, "layout 1 UsedPoints = 6");
            AssertEqual(2, alloc1.PeakData.ModuleLevels[moduleA], "layout 1 moduleA = 2");
            AssertEqual(3, alloc1.PeakData.ModuleLevels[moduleB], "layout 1 moduleB = 3");
            AssertEqual(1, alloc1.PeakData.ModuleLevels[moduleC], "layout 1 moduleC = 1");

            // Over-budget allocation rejected without mutating saved state.
            AssertEqual(CommanderModule.CodePeakPointNotEnough,
                Call<CommanderAllocatePeakResponse>(harnessA, "CommanderAllocatePeak",
                    new CommanderAllocatePeakRequest
                    {
                        VersionId = curVersionId,
                        ModuleLevels = new Dictionary<int, int> { [moduleA] = 3, [moduleB] = 3, [moduleC] = 1 }
                    }).Code,
                "over-budget AllocatePeak rejected");

            // AllocatePeak: distinct layout #2 (zeroing moduleA, reallocating to moduleC).
            CommanderAllocatePeakResponse alloc2 = Call<CommanderAllocatePeakResponse>(harnessA, "CommanderAllocatePeak",
                new CommanderAllocatePeakRequest
                {
                    VersionId = curVersionId,
                    ModuleLevels = new Dictionary<int, int> { [moduleA] = 0, [moduleB] = 1, [moduleC] = 4 }
                });
            AssertEqual(0, alloc2.Code, "AllocatePeak layout 2 succeeds");
            AssertEqual(5, alloc2.PeakData!.UsedPoints, "layout 2 UsedPoints = 5");
            AssertEqual(false, alloc2.PeakData.ModuleLevels.ContainsKey(moduleA), "zeroed module omitted");
            AssertEqual(1, alloc2.PeakData.ModuleLevels[moduleB], "layout 2 moduleB = 1");
            AssertEqual(4, alloc2.PeakData.ModuleLevels[moduleC], "layout 2 moduleC = 4");

            // Reset & refund invariant: all points returned, TotalPoints intact, repeat reset rejected.
            CommanderModuleResetResponse resetResp = Call<CommanderModuleResetResponse>(harnessA, "CommanderModuleReset",
                new CommanderModuleResetRequest { VersionId = curVersionId });
            AssertEqual(0, resetResp.Code, "ModuleReset succeeds");
            AssertEqual(0, resetResp.PeakData!.UsedPoints, "ModuleReset refunds all UsedPoints");
            AssertEqual(expectedPointsAtPeak5, resetResp.PeakData.TotalPoints, "ModuleReset preserves TotalPoints");
            AssertEqual(0, resetResp.PeakData.ModuleLevels.Count, "ModuleReset clears ModuleLevels");
            AssertEqual(CommanderModule.CodeModuleNoneToReset,
                Call<CommanderModuleResetResponse>(harnessA, "CommanderModuleReset",
                    new CommanderModuleResetRequest { VersionId = curVersionId }).Code,
                "repeat ModuleReset rejected");

            // AllocatePeak with null ModuleLevels (XMessagePack empty Lua table nil) after allocating 1 point.
            AssertEqual(0, Call<CommanderModuleUpResponse>(harnessA, "CommanderModuleUp",
                new CommanderModuleUpRequest { VersionId = curVersionId, ModuleId = moduleB, TargetLevel = 2 }).Code,
                "re-allocate after reset proves full refund");
            CommanderAllocatePeakResponse allocNil = Call<CommanderAllocatePeakResponse>(harnessA, "CommanderAllocatePeak",
                new CommanderAllocatePeakRequest { VersionId = curVersionId, ModuleLevels = null });
            AssertEqual(0, allocNil.Code, "AllocatePeak with null ModuleLevels clears allocation");
            AssertEqual(0, allocNil.PeakData!.UsedPoints, "null ModuleLevels sets UsedPoints = 0");

            // Re-allocate before persistence checks so non-trivial ModuleLevels are saved.
            AssertEqual(0, Call<CommanderAllocatePeakResponse>(harnessA, "CommanderAllocatePeak",
                new CommanderAllocatePeakRequest
                {
                    VersionId = curVersionId,
                    ModuleLevels = new Dictionary<int, int> { [moduleA] = 2, [moduleC] = 2 }
                }).Code, "save non-trivial allocation for persistence check");

            // 8. Cap verification: BaseLevel maxes at 15 and PeakLevel maxes at 10.
            AssertEqual(true, CommanderModule.GrantCommanderItem(harnessA.Session, baseExpItemId, 100_000), "grant huge base exp");
            NotifyCommanderLevelUpdate maxBasePush = ReadPush<NotifyCommanderLevelUpdate>(harnessA, nameof(NotifyCommanderLevelUpdate));
            AssertEqual(maxBaseLevel, maxBasePush.BaseLevel, "BaseLevel capped at max table level");
            AssertEqual(true, maxBasePush.UnlockedSkills!.Contains(lockedBonusSkillId), "all level bonus skills auto-unlocked at max");

            AssertEqual(true, CommanderModule.GrantCommanderItem(harnessA.Session, peakExpItemId, 100_000), "grant huge peak exp");
            NotifyCommanderLevelUpdate maxPeakPush = ReadPush<NotifyCommanderLevelUpdate>(harnessA, nameof(NotifyCommanderLevelUpdate));
            AssertEqual(maxPeakLevel, maxPeakPush.PeakData!.PeakLevel, "PeakLevel capped at max table level");
            AssertEqual(maxPeakPoints, maxPeakPush.PeakData.TotalPoints, "TotalPoints capped at max sum(AddPoints)");

            // 9. Real MongoDB reload + raw BSON serializer round-trip + per-player isolation.
            CommanderData? dbReloaded = CommanderData.TryFromPlayerId(playerIdA);
            AssertEqual(true, dbReloaded is not null, "CommanderData persisted in MongoDB");
            CommanderData bsonReloaded = BsonSerializer.Deserialize<CommanderData>(dbReloaded!.ToBson());
            AssertEqual(playerIdA, bsonReloaded.PlayerId, "BSON reload PlayerId");
            AssertEqual(maxBaseLevel, bsonReloaded.BaseLevel, "BSON reload BaseLevel");
            AssertEqual((long)(expToFirstSkillLevel + 100_000), bsonReloaded.BaseExp, "BSON reload BaseExp");
            AssertEqual(curVersionId, bsonReloaded.CurVersionId, "BSON reload CurVersionId");
            AssertEqual(400, bsonReloaded.SupplyByVersion[curVersionId], "BSON reload SupplyByVersion");
            AssertEqual(true, bsonReloaded.UnlockedSkills.Contains(gatedSkillRow.Id), "BSON reload retains gated skill");
            AssertEqual(true, bsonReloaded.UnlockedSkills.Contains(lockedBonusSkillId), "BSON reload retains bonus skills");
            CommanderPeakDataState reloadedPeak = bsonReloaded.PeakDataList.Single(p => p.VersionId == curVersionId);
            AssertEqual(maxPeakLevel, reloadedPeak.PeakLevel, "BSON reload PeakLevel");
            AssertEqual(maxPeakPoints, reloadedPeak.TotalPoints, "BSON reload TotalPoints");
            AssertEqual(4, reloadedPeak.UsedPoints, "BSON reload UsedPoints");
            AssertEqual(2, reloadedPeak.ModuleLevels[moduleA], "BSON reload moduleA level");
            AssertEqual(2, reloadedPeak.ModuleLevels[moduleC], "BSON reload moduleC level");

            // Fresh CommanderDataRequest on playerB proves complete per-player isolation.
            CommanderDataResponse dataB = Call<CommanderDataResponse>(harnessB, "CommanderData", new CommanderDataRequest());
            AssertEqual(0, dataB.Code, "playerB CommanderDataRequest succeeds");
            AssertEqual(1, dataB.CommanderData!.BaseLevel, "playerB isolated BaseLevel=1");
            AssertEqual(0L, dataB.CommanderData.BaseExp, "playerB isolated BaseExp=0");
            AssertEqual(0, dataB.CommanderData.PeakDataList[0].PeakLevel, "playerB isolated PeakLevel=0");
            AssertEqual(0, dataB.CommanderData.PeakDataList[0].UsedPoints, "playerB isolated UsedPoints=0");
            AssertEqual(0, dataB.CommanderData.SupplyByVersion[curVersionId], "playerB isolated Supply=0");
            AssertEqual(true, dataB.CommanderData.UnlockedSkills.Contains(gatedSkillRow.Id), "playerB retains its own unlocked skill");
            AssertEqual(false, dataB.CommanderData.UnlockedSkills.Contains(lockedBonusSkillId), "playerB does not leak playerA bonus skills");
        }
        finally
        {
            CommanderData.DeleteForPlayerId(playerIdA);
            CommanderData.DeleteForPlayerId(playerIdB);
        }

        Console.WriteLine("Commander compatibility check passed.");
    }
}
