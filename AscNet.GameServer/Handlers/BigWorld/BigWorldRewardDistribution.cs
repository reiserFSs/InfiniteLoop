using AscNet.Common.Database;
using AscNet.Common.Util;
using AscNet.Table.V2.share.bigworld.common.reward;
using AscNet.Table.V2.share.statussyncfight.fightreward;
using AscNet.Table.V2.share.statussyncfight.rewarddistribution;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Handlers.BigWorld
{
    // Server-side 7.0 StatusSyncFight RewardDistribution processor (LevelRewardDistribution.tsv + FightItem.tsv).
    // Authoritative ERewardDistributionContentType (7.0 dump.cs:990636):
    //   1 = BigWorldReward (BigWorldRewardGroup -> Commander Field Experience 37000001)
    //   2 = MainlineQuestItemRewardGroup (DlcMainlineQuestItemRewardGroup -> Mainline TempItems consumables)
    //   3 = BigWorldRewardGroup (BigWorldRewardGroup -> Commander Tactical Merit 37000002 when Condition 861139 holds)
    //
    // AscNet policy: SourceType 6 (MobSpawnerWaveFightReward) grants wave FightItems on wave clear when EnableDeathDrop
    // is set, because client-simulated per-hit frame drops (EnableFrameDrop) are not replicated to the server.
    internal static class BigWorldRewardDistribution
    {
        private const int SourceNpcDie = 1;
        private const int SourceObjectiveNodeComplete = 2;
        private const int SourceLevelNpcFightReward = 4;
        private const int SourceMobSpawnerWaveMobDie = 5;
        private const int SourceMobSpawnerWaveFightReward = 6;

        private const int ContentBigWorldReward = 1;
        private const int ContentMainlineQuestItemRewardGroup = 2;
        private const int ContentBigWorldRewardGroup = 3;

        private sealed record ProcessEntry(
            string GroupKey,
            int ProcessIndex,
            int SourceType,
            int LevelId,
            int TargetId,
            int SubId,
            Dictionary<int, int> DropContent,
            int[] FightRewardIds,
            bool EnableDeathDrop,
            bool EnableFrameDrop);

        private sealed class RewardDistributionTables
        {
            public Dictionary<(int BtHostId, int BtNodeId), List<ProcessEntry>> ByBtNode { get; } = new();
            public Dictionary<(int LevelId, int PlaceId, int WaveNum), List<ProcessEntry>> BySpawnerWave { get; } = new();
            public Dictionary<(int LevelId, int PlaceId), List<ProcessEntry>> ByLevelNpc { get; } = new();
            public Dictionary<int, FightItemTable> FightItems { get; } = new();
            public Dictionary<int, BigWorldRewardGroupTable> BigWorldRewardGroups { get; } = new();
            public Dictionary<int, BigWorldRewardTable> BigWorldRewards { get; } = new();
            public Dictionary<int, BigWorldRewardGoodsTable> BigWorldRewardGoods { get; } = new();

            public RewardDistributionTables()
            {
                foreach (FightItemTable item in TableReaderV2.Parse<FightItemTable>())
                    FightItems[item.Id] = item;
                foreach (BigWorldRewardGroupTable g in TableReaderV2.Parse<BigWorldRewardGroupTable>())
                    BigWorldRewardGroups[g.Id] = g;
                foreach (BigWorldRewardTable r in TableReaderV2.Parse<BigWorldRewardTable>())
                    BigWorldRewards[r.Id] = r;
                foreach (BigWorldRewardGoodsTable rg in TableReaderV2.Parse<BigWorldRewardGoodsTable>())
                    BigWorldRewardGoods[rg.Id] = rg;

                foreach (LevelRewardDistributionTable row in TableReaderV2.Parse<LevelRewardDistributionTable>())
                {
                    Dictionary<int, int> drops = new();
                    if (!string.IsNullOrWhiteSpace(row.DropContentJson))
                    {
                        JObject obj = JObject.Parse(row.DropContentJson);
                        foreach (JProperty prop in obj.Properties())
                        {
                            if (int.TryParse(prop.Name, out int key) && prop.Value.Value<int>() is > 0 and int val)
                                drops[key] = val;
                        }
                    }

                    int[] fightIds = string.IsNullOrWhiteSpace(row.FightRewardIds)
                        ? []
                        : row.FightRewardIds.Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(s => int.TryParse(s.Trim(), out int id) ? id : 0)
                            .Where(id => id > 0)
                            .ToArray();

                    if (drops.Count == 0 && fightIds.Length == 0)
                        continue;

                    ProcessEntry entry = new(
                        row.GroupKey ?? string.Empty,
                        row.ProcessIndex,
                        row.SourceType,
                        row.LevelId,
                        row.TargetId,
                        row.SubId,
                        drops,
                        fightIds,
                        row.EnableDeathDrop != 0,
                        row.EnableFrameDrop != 0);

                    switch (row.SourceType)
                    {
                        case SourceObjectiveNodeComplete:
                            Add(ByBtNode, (row.TargetId, row.SubId), entry);
                            break;
                        case SourceMobSpawnerWaveMobDie:
                        case SourceMobSpawnerWaveFightReward:
                            Add(BySpawnerWave, (row.LevelId, row.TargetId, row.SubId), entry);
                            break;
                        case SourceNpcDie:
                        case SourceLevelNpcFightReward:
                            Add(ByLevelNpc, (row.LevelId, row.TargetId), entry);
                            break;
                    }
                }
            }

            private static void Add<TKey>(Dictionary<TKey, List<ProcessEntry>> map, TKey key, ProcessEntry entry)
                where TKey : notnull
            {
                if (!map.TryGetValue(key, out List<ProcessEntry>? list))
                {
                    list = [];
                    map[key] = list;
                }
                list.Add(entry);
            }
        }

        private static readonly Lazy<RewardDistributionTables> Tables = new(() => new RewardDistributionTables());

        internal static void OnBtNodeCompleted(Session session, int btHostId, int btNodeId)
        {
            if (btHostId <= 0 || btNodeId <= 0)
                return;
            if (!Tables.Value.ByBtNode.TryGetValue((btHostId, btNodeId), out List<ProcessEntry>? entries))
                return;
            foreach (ProcessEntry entry in entries)
                ExecuteProcess(session, BigWorldModule.ActiveLevelId(session), entry);
        }

        internal static void OnMobSpawnerWaveCleared(Session session, int levelId, int spawnerPlaceId, int waveNumber)
        {
            if (levelId <= 0 || spawnerPlaceId <= 0 || waveNumber <= 0)
                return;
            if (!Tables.Value.BySpawnerWave.TryGetValue((levelId, spawnerPlaceId, waveNumber), out List<ProcessEntry>? entries))
                return;
            foreach (ProcessEntry entry in entries)
                ExecuteProcess(session, levelId, entry);
        }

        internal static void OnLevelNpcDied(Session session, int levelId, int placeId)
        {
            if (levelId <= 0 || placeId <= 0)
                return;
            if (!Tables.Value.ByLevelNpc.TryGetValue((levelId, placeId), out List<ProcessEntry>? entries))
                return;
            foreach (ProcessEntry entry in entries)
                ExecuteProcess(session, levelId, entry);
        }

        private static void ExecuteProcess(Session session, int levelId, ProcessEntry entry)
        {
            RewardDistributionTables tables = Tables.Value;

            if (entry.DropContent.Count > 0)
            {
                BigWorldMainlineData mainline = BigWorldMainlineData.LoadOrCreate(session.player.PlayerData.Id);
                bool mainlineChanged = false;

                foreach ((int dropKey, int rewardId) in entry.DropContent.OrderBy(kv => kv.Key))
                {
                    if (dropKey is ContentBigWorldReward or ContentBigWorldRewardGroup)
                    {
                        if (!tables.BigWorldRewardGroups.TryGetValue(rewardId, out BigWorldRewardGroupTable? group))
                            continue;
                        if (GrantBigWorldRewardGroup(session, mainline, group, tables))
                            mainlineChanged = true;
                    }
                    else if (dropKey == ContentMainlineQuestItemRewardGroup)
                    {
                        // Temp-bag consumables reset on level leave/re-entry; grant on the shared mainline document
                        // and let the single Save() below persist without a lost-update race.
                        if (BigWorldMainlineModule.GrantTempQuestItemRewardGroup(session, mainline, rewardId, out _, save: false))
                            mainlineChanged = true;
                    }
                }

                if (mainlineChanged)
                    mainline.Save();
            }

            if (entry.FightRewardIds.Length > 0 && levelId > 0 && entry.EnableDeathDrop)
                ApplyFightRewards(session, levelId, entry.FightRewardIds, tables);
        }

        private static bool GrantBigWorldRewardGroup(
            Session session,
            BigWorldMainlineData mainline,
            BigWorldRewardGroupTable group,
            RewardDistributionTables tables)
        {
            if (group.IsRepeatedReward == 0 && mainline.ClaimedBigWorldRewardGroups.Contains(group.Id))
                return false;

            if (group.RewardConditionIds is > 0 and int condId && !CommanderModule.CheckCondition(session.player, condId))
                return false;

            bool grantedAny = false;
            bool mutatedMainline = false;
            if (group.RewardIds > 0 && tables.BigWorldRewards.TryGetValue(group.RewardIds, out BigWorldRewardTable? bwReward))
            {
                foreach (int subId in bwReward.SubIds ?? [])
                {
                    if (subId <= 0 || !tables.BigWorldRewardGoods.TryGetValue(subId, out BigWorldRewardGoodsTable? goods))
                        continue;
                    if (goods.TemplateId <= 0 || goods.Count <= 0)
                        continue;

                    if (CommanderModule.IsCommanderItem(goods.TemplateId))
                    {
                        if (CommanderModule.GrantCommanderItem(session, goods.TemplateId, goods.Count))
                            grantedAny = true;
                    }
                    else if (BigWorldMainlineModule.GrantMainlineItem(mainline, goods.TemplateId, goods.Count))
                    {
                        grantedAny = true;
                        mutatedMainline = true;
                    }
                }
            }

            if (group.IsRepeatedReward == 0 && grantedAny)
            {
                mainline.ClaimedBigWorldRewardGroups.Add(group.Id);
                mutatedMainline = true;
            }
            return mutatedMainline;
        }

        private static void ApplyFightRewards(Session session, int levelId, int[] fightItemIds, RewardDistributionTables tables)
        {
            bool isMainline = BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId);
            int activeCurPos = isMainline ? BigWorldBtRuntime.GetMainlineCurNpcPos(session) : session.player.BigWorldState.CurNpcPos;
            int targetUuid = BigWorldActors.ActivePlayerNpcUuid(session, levelId, activeCurPos);
            if (targetUuid <= 0)
                return;

            Dictionary<int, int> energyTotals = new();
            HashSet<int> appliedBuffs = [];
            foreach (int itemId in fightItemIds)
            {
                if (!tables.FightItems.TryGetValue(itemId, out FightItemTable? item))
                    continue;
                if (item.EnergyType > 0 && item.EnergyAmount > 0)
                    energyTotals[item.EnergyType] = energyTotals.GetValueOrDefault(item.EnergyType) + item.EnergyAmount;
                if (item.BuffId > 0)
                    appliedBuffs.Add(item.BuffId);
            }

            foreach ((int energyType, int totalAmount) in energyTotals)
            {
                session.SendPush("XRpcComponentAction", BigWorldXRpc.ComponentAction(
                    "RpcChangeEnergyFloatRequest",
                    BigWorldXRpc.Args(energyType, (float)totalAmount, targetUuid),
                    levelId,
                    targetUuid,
                    BigWorldXRpc.PlayerControllerId));
            }
            foreach (int buffId in appliedBuffs)
                BigWorldActionHandlers.SendBuffToUuid(session, levelId, targetUuid, buffId, 1);
        }
    }
}
