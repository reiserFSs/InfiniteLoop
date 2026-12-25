using System.Runtime.CompilerServices;
using AscNet.Common.Database;
using AscNet.Common.Database.Models;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers.BigWorld;
using AscNet.Table.V2.share.commander;
using AscNet.Table.V2.share.condition;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace AscNet.GameServer.Handlers
{
    public static class CommanderModule
    {
        // Official Commander error codes from en-7.0 CodeText.
        public const int CodeSuccess = 0;
        public const int CodeDataNotExist = 25400001;
        public const int CodeVersionCfgNotExist = 25400002;
        public const int CodeBaseLevelCfgNotExist = 25400003;
        public const int CodePeakLevelCfgNotExist = 25400004;
        public const int CodeModuleCfgNotExist = 25400005;
        public const int CodeSkillCannotUnlock = 25400007;
        public const int CodeSkillAlreadyUnlock = 25400008;
        public const int CodeLevelNotEnough = 25400009;
        public const int CodePeakNotUnlock = 25400010;
        public const int CodeModuleLevelInvalid = 25400011;
        public const int CodeModuleLevelMax = 25400012;
        public const int CodePeakPointNotEnough = 25400013;
        public const int CodeModuleNoneToReset = 25400014;
        public const int CodeItemNotExist = 25400016;
        public const int CodeItemTypeError = 25400017;

        public const int RewardTypeCommanderItem = 38;

        private const int ItemTypeBaseExp = 1;
        private const int ItemTypePeakExp = 2;
        private const int ItemTypeSupply = 3;

        private const int QuestStateFinished = 3;
        private const int ObjectiveStateFinished = 6;
        private const int ConditionTypeCommanderBaseLevel = 23801;
        private const int ConditionTypeQuestObjectiveFinish = 10101003;

        private sealed class CommanderTableCache
        {
            public Dictionary<int, CommanderBaseLevelTable> BaseLevels { get; } = new();
            public Dictionary<int, long> BaseLevelTotalExp { get; } = new();
            public int MinBaseLevel { get; }
            public int MaxBaseLevel { get; }
            public Dictionary<int, int> BonusSkillUnlockLevel { get; } = new();
            public Dictionary<int, CommanderBaseSkillUnlockTable> BaseSkillUnlocks { get; } = new();
            public Dictionary<int, CommanderSkillTable> Skills { get; } = new();
            public Dictionary<int, CommanderItemTable> Items { get; } = new();
            public Dictionary<int, CommanderAttribTable> Attribs { get; } = new();
            public Dictionary<int, ConditionTable> Conditions { get; } = new();
            public Dictionary<int, Dictionary<int, CommanderPeakLevelTable>> PeakLevelsByVersion { get; } = new();
            public Dictionary<int, Dictionary<int, long>> PeakTotalExpByVersion { get; } = new();
            public Dictionary<int, Dictionary<int, int>> PeakTotalPointsByVersion { get; } = new();
            public Dictionary<int, int> MaxPeakLevelByVersion { get; } = new();
            public Dictionary<int, Dictionary<int, Dictionary<int, CommanderModuleTable>>> ModulesByVersion { get; } = new();
            public Dictionary<int, Dictionary<int, int>> ModuleMaxLevelByVersion { get; } = new();
            public List<int> Versions { get; } = new();
            public int DefaultVersionId { get; }

            public CommanderTableCache()
            {
                List<CommanderBaseLevelTable> baseRows = TableReaderV2.Parse<CommanderBaseLevelTable>()
                    .OrderBy(r => r.Level)
                    .ToList();
                foreach (CommanderBaseLevelTable row in baseRows)
                    BaseLevels[row.Level] = row;

                MinBaseLevel = baseRows.Count > 0 ? baseRows[0].Level : 1;
                MaxBaseLevel = baseRows.Count > 0 ? baseRows[^1].Level : 1;

                // CommanderBaseLevel.UpExp is incremental (from level-1 to level); BaseExp on wire is cumulative.
                long baseCumulative = 0;
                for (int level = MinBaseLevel; level <= MaxBaseLevel; level++)
                {
                    if (level > MinBaseLevel && BaseLevels.TryGetValue(level, out CommanderBaseLevelTable? row))
                        baseCumulative += row.UpExp;
                    BaseLevelTotalExp[level] = baseCumulative;

                    if (BaseLevels.TryGetValue(level, out CommanderBaseLevelTable? unlockRow) && unlockRow.UnlockSkillIds is { Count: > 0 })
                    {
                        foreach (int skillId in unlockRow.UnlockSkillIds)
                        {
                            if (skillId > 0)
                                BonusSkillUnlockLevel[skillId] = level;
                        }
                    }
                }

                foreach (CommanderBaseSkillUnlockTable row in TableReaderV2.Parse<CommanderBaseSkillUnlockTable>())
                    BaseSkillUnlocks[row.Id] = row;

                foreach (CommanderSkillTable row in TableReaderV2.Parse<CommanderSkillTable>())
                    Skills[row.Id] = row;

                foreach (CommanderItemTable row in TableReaderV2.Parse<CommanderItemTable>())
                    Items[row.Id] = row;

                foreach (CommanderAttribTable row in TableReaderV2.Parse<CommanderAttribTable>())
                    Attribs[row.Id] = row;

                foreach (ConditionTable row in TableReaderV2.Parse<ConditionTable>())
                    Conditions[row.Id] = row;

                HashSet<int> versionSet = new();

                foreach (IGrouping<int, CommanderPeakLevelTable> group in TableReaderV2.Parse<CommanderPeakLevelTable>().GroupBy(r => r.VersionId))
                {
                    int versionId = group.Key;
                    versionSet.Add(versionId);
                    List<CommanderPeakLevelTable> ordered = group.OrderBy(r => r.PeakLevel).ToList();
                    Dictionary<int, CommanderPeakLevelTable> levelMap = new();
                    Dictionary<int, long> expMap = new();
                    Dictionary<int, int> pointsMap = new();
                    int maxLevel = 0;
                    long peakCumulativeExp = 0;
                    int peakCumulativePoints = 0;

                    foreach (CommanderPeakLevelTable row in ordered)
                    {
                        levelMap[row.PeakLevel] = row;
                        if (row.PeakLevel > maxLevel)
                            maxLevel = row.PeakLevel;
                        if (row.PeakLevel > 0)
                            peakCumulativeExp += row.UpExp;
                        peakCumulativePoints += row.AddPoints;
                        expMap[row.PeakLevel] = peakCumulativeExp;
                        pointsMap[row.PeakLevel] = peakCumulativePoints;
                    }

                    PeakLevelsByVersion[versionId] = levelMap;
                    PeakTotalExpByVersion[versionId] = expMap;
                    PeakTotalPointsByVersion[versionId] = pointsMap;
                    MaxPeakLevelByVersion[versionId] = maxLevel;
                }

                foreach (CommanderModuleTable row in TableReaderV2.Parse<CommanderModuleTable>())
                {
                    versionSet.Add(row.VersionId);
                    if (!ModulesByVersion.TryGetValue(row.VersionId, out var versionModules))
                    {
                        versionModules = new Dictionary<int, Dictionary<int, CommanderModuleTable>>();
                        ModulesByVersion[row.VersionId] = versionModules;
                    }
                    if (!versionModules.TryGetValue(row.ModuleId, out var levelMap))
                    {
                        levelMap = new Dictionary<int, CommanderModuleTable>();
                        versionModules[row.ModuleId] = levelMap;
                    }
                    levelMap[row.Level] = row;

                    if (!ModuleMaxLevelByVersion.TryGetValue(row.VersionId, out var maxMap))
                    {
                        maxMap = new Dictionary<int, int>();
                        ModuleMaxLevelByVersion[row.VersionId] = maxMap;
                    }
                    if (!maxMap.TryGetValue(row.ModuleId, out int curMax) || row.Level > curMax)
                        maxMap[row.ModuleId] = row.Level;
                }

                Versions = versionSet.OrderBy(v => v).ToList();
                // AscNet policy: CommanderVersion.tab is absent from en-7.0 bytes, so the active version
                // defaults to the latest version authored in CommanderPeakLevel / CommanderModule.
                DefaultVersionId = Versions.Count > 0 ? Versions[^1] : 0;
            }
        }

        private static readonly Lazy<CommanderTableCache> Tables = new(() => new CommanderTableCache());

        [RequestPacketHandler("CommanderDataRequest")]
        public static void CommanderDataRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<CommanderDataRequest>();
            CommanderData data = LoadOrCreateData(session.player);
            session.SendResponse(new CommanderDataResponse
            {
                Code = CodeSuccess,
                CommanderData = ToDto(data)
            }, packet.Id);
        }

        [RequestPacketHandler("CommanderUnlockSkillRequest")]
        public static void CommanderUnlockSkillRequestHandler(Session session, Packet.Request packet)
        {
            CommanderUnlockSkillRequest req = packet.Deserialize<CommanderUnlockSkillRequest>();
            CommanderData data = LoadOrCreateData(session.player);
            CommanderTableCache tables = Tables.Value;

            if (req.SkillId <= 0 || !tables.Skills.ContainsKey(req.SkillId))
            {
                session.SendResponse(new CommanderUnlockSkillResponse
                {
                    Code = CodeSkillCannotUnlock,
                    UnlockedSkills = data.UnlockedSkills.ToList()
                }, packet.Id);
                return;
            }

            if (data.UnlockedSkills.Contains(req.SkillId))
            {
                session.SendResponse(new CommanderUnlockSkillResponse
                {
                    Code = CodeSkillAlreadyUnlock,
                    UnlockedSkills = data.UnlockedSkills.ToList()
                }, packet.Id);
                return;
            }

            int errorCode = ValidateSkillUnlock(session.player, data, req.SkillId, tables);
            if (errorCode != CodeSuccess)
            {
                session.SendResponse(new CommanderUnlockSkillResponse
                {
                    Code = errorCode,
                    UnlockedSkills = data.UnlockedSkills.ToList()
                }, packet.Id);
                return;
            }

            data.UnlockedSkills.Add(req.SkillId);
            data.UnlockedSkills.Sort();
            data.Save();

            session.SendResponse(new CommanderUnlockSkillResponse
            {
                Code = CodeSuccess,
                UnlockedSkills = data.UnlockedSkills.ToList()
            }, packet.Id);
            SyncCultivationDeltaToActiveNpc(session, data);
        }

        [RequestPacketHandler("CommanderModuleUpRequest")]
        public static void CommanderModuleUpRequestHandler(Session session, Packet.Request packet)
        {
            CommanderModuleUpRequest req = packet.Deserialize<CommanderModuleUpRequest>();
            CommanderTableCache tables = Tables.Value;

            if (!IsValidVersion(req.VersionId, tables))
            {
                session.SendResponse(new CommanderModuleUpResponse { Code = CodeVersionCfgNotExist }, packet.Id);
                return;
            }

            if (!TryGetModuleLevels(req.VersionId, req.ModuleId, tables, out Dictionary<int, CommanderModuleTable>? levelMap, out int maxLevel))
            {
                session.SendResponse(new CommanderModuleUpResponse { Code = CodeModuleCfgNotExist }, packet.Id);
                return;
            }

            CommanderData data = LoadOrCreateData(session.player);
            CommanderPeakDataState peak = GetOrCreatePeakState(data, req.VersionId, tables);
            int currentLevel = peak.ModuleLevels.GetValueOrDefault(req.ModuleId, 0);

            if (currentLevel >= maxLevel)
            {
                session.SendResponse(new CommanderModuleUpResponse
                {
                    Code = CodeModuleLevelMax,
                    PeakData = ToPeakDto(peak)
                }, packet.Id);
                return;
            }

            if (req.TargetLevel <= currentLevel || req.TargetLevel > maxLevel || !levelMap!.ContainsKey(req.TargetLevel))
            {
                session.SendResponse(new CommanderModuleUpResponse
                {
                    Code = CodeModuleLevelInvalid,
                    PeakData = ToPeakDto(peak)
                }, packet.Id);
                return;
            }

            int totalPoints = GetPeakTotalPoints(req.VersionId, peak.PeakLevel, tables);
            int usedPoints = ComputeUsedPoints(req.VersionId, peak.ModuleLevels, tables);
            int deltaCost = 0;
            for (int level = currentLevel + 1; level <= req.TargetLevel; level++)
            {
                if (!levelMap.TryGetValue(level, out CommanderModuleTable? stepCfg))
                {
                    session.SendResponse(new CommanderModuleUpResponse
                    {
                        Code = CodeModuleLevelInvalid,
                        PeakData = ToPeakDto(peak)
                    }, packet.Id);
                    return;
                }
                deltaCost += stepCfg.CostPoints;
            }

            if (usedPoints + deltaCost > totalPoints)
            {
                session.SendResponse(new CommanderModuleUpResponse
                {
                    Code = CodePeakPointNotEnough,
                    PeakData = ToPeakDto(peak)
                }, packet.Id);
                return;
            }

            peak.ModuleLevels[req.ModuleId] = req.TargetLevel;
            peak.TotalPoints = totalPoints;
            peak.UsedPoints = usedPoints + deltaCost;
            data.Save();

            session.SendResponse(new CommanderModuleUpResponse
            {
                Code = CodeSuccess,
                PeakData = ToPeakDto(peak)
            }, packet.Id);
            SyncCultivationDeltaToActiveNpc(session, data);
        }

        [RequestPacketHandler("CommanderAllocatePeakRequest")]
        public static void CommanderAllocatePeakRequestHandler(Session session, Packet.Request packet)
        {
            CommanderAllocatePeakRequest req = packet.Deserialize<CommanderAllocatePeakRequest>();
            CommanderTableCache tables = Tables.Value;

            if (!IsValidVersion(req.VersionId, tables))
            {
                session.SendResponse(new CommanderAllocatePeakResponse { Code = CodeVersionCfgNotExist }, packet.Id);
                return;
            }

            CommanderData data = LoadOrCreateData(session.player);
            CommanderPeakDataState peak = GetOrCreatePeakState(data, req.VersionId, tables);
            Dictionary<int, int> requested = req.ModuleLevels ?? new Dictionary<int, int>();

            Dictionary<int, int> normalized = new();
            int newUsedPoints = 0;
            foreach ((int moduleId, int targetLevel) in requested)
            {
                if (!TryGetModuleLevels(req.VersionId, moduleId, tables, out Dictionary<int, CommanderModuleTable>? levelMap, out int maxLevel))
                {
                    session.SendResponse(new CommanderAllocatePeakResponse
                    {
                        Code = CodeModuleCfgNotExist,
                        PeakData = ToPeakDto(peak)
                    }, packet.Id);
                    return;
                }

                if (targetLevel < 0 || targetLevel > maxLevel || (targetLevel > 0 && !levelMap!.ContainsKey(targetLevel)))
                {
                    session.SendResponse(new CommanderAllocatePeakResponse
                    {
                        Code = CodeModuleLevelInvalid,
                        PeakData = ToPeakDto(peak)
                    }, packet.Id);
                    return;
                }

                if (targetLevel > 0)
                {
                    int moduleCost = 0;
                    for (int level = 1; level <= targetLevel; level++)
                    {
                        if (!levelMap!.TryGetValue(level, out CommanderModuleTable? stepCfg))
                        {
                            session.SendResponse(new CommanderAllocatePeakResponse
                            {
                                Code = CodeModuleLevelInvalid,
                                PeakData = ToPeakDto(peak)
                            }, packet.Id);
                            return;
                        }
                        moduleCost += stepCfg.CostPoints;
                    }
                    newUsedPoints += moduleCost;
                    normalized[moduleId] = targetLevel;
                }
            }

            int totalPoints = GetPeakTotalPoints(req.VersionId, peak.PeakLevel, tables);
            if (newUsedPoints > totalPoints)
            {
                session.SendResponse(new CommanderAllocatePeakResponse
                {
                    Code = CodePeakPointNotEnough,
                    PeakData = ToPeakDto(peak)
                }, packet.Id);
                return;
            }

            peak.ModuleLevels = normalized;
            peak.TotalPoints = totalPoints;
            peak.UsedPoints = newUsedPoints;
            data.Save();

            session.SendResponse(new CommanderAllocatePeakResponse
            {
                Code = CodeSuccess,
                PeakData = ToPeakDto(peak)
            }, packet.Id);
            SyncCultivationDeltaToActiveNpc(session, data);
        }

        [RequestPacketHandler("CommanderModuleResetRequest")]
        public static void CommanderModuleResetRequestHandler(Session session, Packet.Request packet)
        {
            CommanderModuleResetRequest req = packet.Deserialize<CommanderModuleResetRequest>();
            CommanderTableCache tables = Tables.Value;

            if (!IsValidVersion(req.VersionId, tables))
            {
                session.SendResponse(new CommanderModuleResetResponse { Code = CodeVersionCfgNotExist }, packet.Id);
                return;
            }

            CommanderData data = LoadOrCreateData(session.player);
            CommanderPeakDataState peak = GetOrCreatePeakState(data, req.VersionId, tables);
            int currentUsed = ComputeUsedPoints(req.VersionId, peak.ModuleLevels, tables);

            if (currentUsed <= 0 && !peak.ModuleLevels.Values.Any(level => level > 0))
            {
                session.SendResponse(new CommanderModuleResetResponse
                {
                    Code = CodeModuleNoneToReset,
                    PeakData = ToPeakDto(peak)
                }, packet.Id);
                return;
            }

            peak.ModuleLevels.Clear();
            peak.UsedPoints = 0;
            peak.TotalPoints = GetPeakTotalPoints(req.VersionId, peak.PeakLevel, tables);
            data.Save();

            session.SendResponse(new CommanderModuleResetResponse
            {
                Code = CodeSuccess,
                PeakData = ToPeakDto(peak)
            }, packet.Id);
            SyncCultivationDeltaToActiveNpc(session, data);
        }

        // XCommanderAgency:InitRpc() registers only NotifyCommanderLevelUpdate and NotifyCommanderSkillUnlocked;
        // the client fetches full data lazily via CommanderDataRequest on UI/HUD open rather than on login.
        public static void SendLoginNotify(Session session)
        {
            _ = session;
        }

        // Non-persisting load for multi-document reward transactions; avoids inserting a row until Save().
        public static CommanderData LoadOrCreateDataForTransaction(Player player)
        {
            CommanderTableCache tables = Tables.Value;
            CommanderData? existing = CommanderData.TryFromPlayerId(player.PlayerData.Id);
            if (existing is null)
                return CreateDefaultData(player, tables);
            ReconcileData(player, existing, tables);
            return existing;
        }

        public static CommanderData Snapshot(CommanderData source) =>
            BsonSerializer.Deserialize<CommanderData>(source.ToBson());

        public static NotifyCommanderLevelUpdate BuildCurrentLevelUpdate(CommanderData data)
        {
            CommanderTableCache tables = Tables.Value;
            int versionId = data.CurVersionId;
            CommanderPeakDataState peak = GetOrCreatePeakState(data, versionId, tables);
            return new NotifyCommanderLevelUpdate
            {
                BaseLevel = data.BaseLevel,
                BaseExp = data.BaseExp,
                VersionId = versionId,
                Supply = data.SupplyByVersion.GetValueOrDefault(versionId, 0),
                UnlockedSkills = data.UnlockedSkills.ToList(),
                PeakData = ToPeakDto(peak),
                BaseLevelUp = false,
                AutoUnlockedSkills = new List<int>()
            };
        }

        /// <summary>
        /// Grants a CommanderItem (RewardType = 38: Type 1 = BaseExp, Type 2 = PeakExp, Type 3 = Supply),
        /// optionally persists CommanderData, and returns the NotifyCommanderLevelUpdate payload for the caller to push.
        /// Returns null when templateId is unknown or count is non-positive.
        /// </summary>
        public static NotifyCommanderLevelUpdate? GrantCommanderItem(Player player, int templateId, int count, bool save = true)
        {
            if (count <= 0 || !Tables.Value.Items.ContainsKey(templateId))
                return null;

            CommanderData data = save
                ? LoadOrCreateData(player)
                : LoadOrCreateDataForTransaction(player);
            NotifyCommanderLevelUpdate? notify = GrantCommanderItem(player, data, templateId, count);
            if (notify is not null && save)
                data.Save();
            return notify;
        }

        // Non-saving overload for transactional RewardHandler staging (caller owns persistence and rollback).
        public static NotifyCommanderLevelUpdate? GrantCommanderItem(Player player, CommanderData data, int templateId, int count)
        {
            if (count <= 0)
                return null;

            CommanderTableCache tables = Tables.Value;
            if (!tables.Items.TryGetValue(templateId, out CommanderItemTable? itemCfg))
                return null;

            int versionId = data.CurVersionId;
            CommanderPeakDataState peak = GetOrCreatePeakState(data, versionId, tables);

            int oldBaseLevel = data.BaseLevel;
            List<int> autoUnlockedSkills = new();

            switch (itemCfg.Type)
            {
                case ItemTypeBaseExp:
                    data.BaseExp += count;
                    while (data.BaseLevel < tables.MaxBaseLevel)
                    {
                        int nextLevel = data.BaseLevel + 1;
                        if (!tables.BaseLevels.TryGetValue(nextLevel, out CommanderBaseLevelTable? nextCfg))
                            break;
                        if (!tables.BaseLevelTotalExp.TryGetValue(nextLevel, out long requiredTotalExp) || data.BaseExp < requiredTotalExp)
                            break;
                        if (nextCfg.UpConditionId > 0 && !EvaluateCondition(player, data, nextCfg.UpConditionId, tables))
                            break;

                        data.BaseLevel = nextLevel;
                        if (nextCfg.UnlockSkillIds is { Count: > 0 })
                        {
                            foreach (int skillId in nextCfg.UnlockSkillIds)
                            {
                                if (skillId > 0 && !data.UnlockedSkills.Contains(skillId))
                                {
                                    data.UnlockedSkills.Add(skillId);
                                    autoUnlockedSkills.Add(skillId);
                                }
                            }
                        }
                    }
                    break;

                case ItemTypePeakExp:
                    peak.PeakExp += count;
                    int maxPeakLevel = tables.MaxPeakLevelByVersion.GetValueOrDefault(versionId, 0);
                    if (tables.PeakTotalExpByVersion.TryGetValue(versionId, out Dictionary<int, long>? peakExpMap))
                    {
                        while (peak.PeakLevel < maxPeakLevel)
                        {
                            int nextPeakLevel = peak.PeakLevel + 1;
                            if (!peakExpMap.TryGetValue(nextPeakLevel, out long requiredPeakExp) || peak.PeakExp < requiredPeakExp)
                                break;
                            peak.PeakLevel = nextPeakLevel;
                        }
                    }
                    peak.TotalPoints = GetPeakTotalPoints(versionId, peak.PeakLevel, tables);
                    break;

                case ItemTypeSupply:
                    data.SupplyByVersion[versionId] = data.SupplyByVersion.GetValueOrDefault(versionId, 0) + count;
                    break;

                default:
                    return null;
            }

            data.UnlockedSkills.Sort();
            autoUnlockedSkills.Sort();

            return new NotifyCommanderLevelUpdate
            {
                BaseLevel = data.BaseLevel,
                BaseExp = data.BaseExp,
                VersionId = versionId,
                Supply = data.SupplyByVersion.GetValueOrDefault(versionId, 0),
                UnlockedSkills = data.UnlockedSkills.ToList(),
                PeakData = ToPeakDto(peak),
                BaseLevelUp = data.BaseLevel > oldBaseLevel,
                AutoUnlockedSkills = autoUnlockedSkills
            };
        }

        public static bool IsCommanderItem(int templateId) => Tables.Value.Items.ContainsKey(templateId);

        public static bool GrantCommanderItem(Session session, int templateId, int count)
        {
            NotifyCommanderLevelUpdate? notify = GrantCommanderItem(session.player, templateId, count);
            if (notify is null)
                return false;

            session.SendPush(notify);
            SyncCultivationDeltaToActiveNpc(session, LoadOrCreateData(session.player));
            return true;
        }

        public static List<int> TryAutoUnlockSkills(Session session, bool syncActiveNpc = true)
        {
            CommanderTableCache tables = Tables.Value;
            CommanderData data = LoadOrCreateData(session.player);

            List<int> newlyUnlocked = [];
            foreach (CommanderBaseSkillUnlockTable unlock in tables.BaseSkillUnlocks.Values.OrderBy(u => u.Id))
            {
                if (data.UnlockedSkills.Contains(unlock.Id))
                    continue;
                if (unlock.Condition == 0 || EvaluateCondition(session.player, data, unlock.Condition, tables))
                {
                    data.UnlockedSkills.Add(unlock.Id);
                    newlyUnlocked.Add(unlock.Id);
                }
            }

            if (newlyUnlocked.Count == 0)
                return newlyUnlocked;

            data.UnlockedSkills.Sort();
            data.Save();
            List<int> snapshot = data.UnlockedSkills.ToList();
            foreach (int skillId in newlyUnlocked)
            {
                session.SendPush(new NotifyCommanderSkillUnlocked
                {
                    SkillId = skillId,
                    UnlockedSkills = snapshot
                });
            }
            if (syncActiveNpc)
                SyncCultivationDeltaToActiveNpc(session, data);
            return newlyUnlocked;
        }

        private sealed class AppliedNpcCultivation
        {
            public int LevelId;
            public int ActorUuid;
            public readonly Dictionary<string, int> IntAttribs = new(StringComparer.Ordinal);
            public readonly HashSet<int> AppliedMagicIds = [];
        }

        private static readonly ConditionalWeakTable<Session, AppliedNpcCultivation> SessionCultivations = new();

        internal static void ResetSessionCultivationState(Session session) => SessionCultivations.Remove(session);

        public static List<int> GetActiveSkillMagicIds(CommanderData data)
        {
            CommanderTableCache tables = Tables.Value;
            List<int> magics = [];
            HashSet<int> seen = [];

            void AddSkillMagics(int skillId)
            {
                if (!tables.Skills.TryGetValue(skillId, out CommanderSkillTable? skill) || skill.MagicIds is not { Count: > 0 })
                    return;
                foreach (int magicId in skill.MagicIds)
                {
                    if (magicId > 0 && seen.Add(magicId))
                        magics.Add(magicId);
                }
            }

            foreach (int skillId in data.UnlockedSkills)
                AddSkillMagics(skillId);

            if (data.CurVersionId > 0
                && tables.ModulesByVersion.TryGetValue(data.CurVersionId, out var versionModules))
            {
                CommanderPeakDataState? peak = data.PeakDataList.FirstOrDefault(p => p.VersionId == data.CurVersionId);
                if (peak is not null)
                {
                    foreach ((int moduleId, int modLevel) in peak.ModuleLevels.OrderBy(kv => kv.Key))
                    {
                        if (modLevel <= 0 || !versionModules.TryGetValue(moduleId, out var levelMap))
                            continue;
                        for (int step = 1; step <= modLevel; step++)
                        {
                            if (!levelMap.TryGetValue(step, out CommanderModuleTable? cfg) || cfg.AddSkillIds is not { Count: > 0 })
                                continue;
                            foreach (int skillId in cfg.AddSkillIds)
                                AddSkillMagics(skillId);
                        }
                    }
                }
            }

            return magics;
        }

        internal static void ApplyCultivationToNpc(Session session, int levelId, int actorUuid, int npcId)
        {
            if (levelId <= 0 || actorUuid <= 0
                || !BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId)
                || !BigWorldModule.IsCommandantNpc(npcId))
                return;

            // Reset/bind tracker before TryAutoUnlockSkills so a same-level respawn or trial-team rebuild
            // never pushes cultivation RPCs to a stale destroyed ActorUuid.
            AppliedNpcCultivation tracker = SessionCultivations.GetOrCreateValue(session);
            if (tracker.LevelId != levelId || tracker.ActorUuid != actorUuid)
            {
                tracker.LevelId = levelId;
                tracker.ActorUuid = actorUuid;
                tracker.IntAttribs.Clear();
                tracker.AppliedMagicIds.Clear();
            }
            TryAutoUnlockSkills(session, syncActiveNpc: false);
            CommanderData data = LoadOrCreateData(session.player);
            PushCultivationDelta(session, tracker, data);
        }

        private static void SyncCultivationDeltaToActiveNpc(Session session, CommanderData data)
        {
            if (!BigWorldMainlineModule.IsMainlineWorld(session.BigWorldWorldId))
                return;
            if (!SessionCultivations.TryGetValue(session, out AppliedNpcCultivation? tracker)
                || tracker.LevelId <= 0 || tracker.ActorUuid <= 0
                || tracker.LevelId != BigWorldModule.ActiveLevelId(session))
                return;
            PushCultivationDelta(session, tracker, data);
        }

        private static void PushCultivationDelta(Session session, AppliedNpcCultivation tracker, CommanderData data)
        {
            Dictionary<string, int> desiredAttribs = ComputeCommanderAttributes(data);
            HashSet<string> allKeys = new(desiredAttribs.Keys, StringComparer.Ordinal);
            allKeys.UnionWith(tracker.IntAttribs.Keys);

            foreach (string attrName in allKeys)
            {
                int desired = desiredAttribs.GetValueOrDefault(attrName, 0);
                int applied = tracker.IntAttribs.GetValueOrDefault(attrName, 0);
                int delta = desired - applied;
                if (delta == 0)
                    continue;
                if (!BigWorldModule.TryGetAttribIndex(attrName, out int attribIndex))
                    continue;
                session.SendPush("XRpcComponentAction", BigWorldXRpc.ComponentAction(
                    "RpcAddAttribAdditive", BigWorldXRpc.Args(attribIndex, delta, 0),
                    tracker.LevelId, tracker.ActorUuid, BigWorldXRpc.PlayerControllerId));
                tracker.IntAttribs[attrName] = desired;
            }

            List<int> desiredMagics = GetActiveSkillMagicIds(data);
            HashSet<int> desiredSet = [.. desiredMagics];
            foreach (int removedMagicId in tracker.AppliedMagicIds.Where(id => !desiredSet.Contains(id)).ToList())
            {
                tracker.AppliedMagicIds.Remove(removedMagicId);
                if (BigWorldModule.TryGetAddBuffId(removedMagicId, out int buffTemplateId))
                {
                    session.SendPush("XRpcComponentAction", BigWorldXRpc.ComponentAction(
                        "RpcRequestRemoveBuffByTemplateId", BigWorldXRpc.Args(buffTemplateId),
                        tracker.LevelId, tracker.ActorUuid));
                }
            }

            foreach (int magicId in desiredMagics)
            {
                if (!tracker.AppliedMagicIds.Add(magicId))
                    continue;
                byte[] args = BigWorldXRpc.Args(
                    tracker.LevelId, (int)BigWorldXRpc.PlayerControllerId,
                    tracker.ActorUuid, tracker.ActorUuid,
                    0, 1, magicId, false, false, 0, null, 0, 0);
                session.SendPush("XRpcCommon", BigWorldXRpc.Common("RpcMagic", args, tracker.LevelId));
            }
        }

        public static NotifyCommanderSkillUnlocked? UnlockSkill(Player player, int skillId)
        {
            CommanderTableCache tables = Tables.Value;
            if (skillId <= 0 || !tables.Skills.ContainsKey(skillId))
                return null;

            CommanderData data = LoadOrCreateData(player);
            if (data.UnlockedSkills.Contains(skillId))
                return null;

            if (ValidateSkillUnlock(player, data, skillId, tables) != CodeSuccess)
                return null;

            data.UnlockedSkills.Add(skillId);
            data.UnlockedSkills.Sort();
            data.Save();

            return new NotifyCommanderSkillUnlocked
            {
                SkillId = skillId,
                UnlockedSkills = data.UnlockedSkills.ToList()
            };
        }

        public static bool UnlockSkillAndNotify(Session session, int skillId)
        {
            NotifyCommanderSkillUnlocked? notify = UnlockSkill(session.player, skillId);
            if (notify is null)
                return false;

            session.SendPush(notify);
            SyncCultivationDeltaToActiveNpc(session, LoadOrCreateData(session.player));
            return true;
        }

        public static int GetBaseLevel(Player player)
        {
            CommanderData? existing = CommanderData.TryFromPlayerId(player.PlayerData.Id);
            return existing?.BaseLevel ?? Tables.Value.MinBaseLevel;
        }

        /// <summary>
        /// Mirrors XCommanderControl:_GetLevelAccumulateAttribs by summing CommanderAttrib rows
        /// across BaseLevels 1..data.BaseLevel.
        /// </summary>
        public static Dictionary<string, int> ComputeCommanderAttributes(CommanderData data)
        {
            CommanderTableCache tables = Tables.Value;
            Dictionary<string, int> intAttribs = new(StringComparer.Ordinal);

            void Accumulate(int attrId)
            {
                if (attrId <= 0 || !tables.Attribs.TryGetValue(attrId, out CommanderAttribTable? attribCfg))
                    return;
                if (attribCfg.IntAttribNames is { Count: > 0 } && attribCfg.IntAttribValues is { Count: > 0 })
                {
                    int count = Math.Min(attribCfg.IntAttribNames.Count, attribCfg.IntAttribValues.Count);
                    for (int i = 0; i < count; i++)
                    {
                        string name = attribCfg.IntAttribNames[i];
                        if (string.IsNullOrEmpty(name))
                            continue;
                        intAttribs[name] = intAttribs.GetValueOrDefault(name, 0) + attribCfg.IntAttribValues[i];
                    }
                }
            }

            for (int level = tables.MinBaseLevel; level <= data.BaseLevel; level++)
            {
                if (tables.BaseLevels.TryGetValue(level, out CommanderBaseLevelTable? levelCfg))
                    Accumulate(levelCfg.AttrId);
            }

            return intAttribs;
        }

        public static CommanderData LoadOrCreateData(Player player)
        {
            CommanderTableCache tables = Tables.Value;
            CommanderData data = CommanderData.FromPlayerId(player.PlayerData.Id, () => CreateDefaultData(player, tables));
            if (ReconcileData(player, data, tables))
                data.Save();
            return data;
        }

        private static CommanderData CreateDefaultData(Player player, CommanderTableCache tables)
        {
            int curVersion = tables.DefaultVersionId;
            CommanderData data = new()
            {
                PlayerId = player.PlayerData.Id,
                BaseLevel = tables.MinBaseLevel,
                BaseExp = 0,
                CurVersionId = curVersion,
                UnlockedSkills = new List<int>(),
                PeakDataList = new List<CommanderPeakDataState>(),
                SupplyByVersion = new Dictionary<int, int>()
            };

            ReconcileData(player, data, tables);
            return data;
        }

        private static bool ReconcileData(Player player, CommanderData data, CommanderTableCache tables)
        {
            bool changed = false;
            data.NormalizeContainers();

            if (data.BaseLevel < tables.MinBaseLevel)
            {
                data.BaseLevel = tables.MinBaseLevel;
                changed = true;
            }
            else if (data.BaseLevel > tables.MaxBaseLevel)
            {
                data.BaseLevel = tables.MaxBaseLevel;
                changed = true;
            }

            if (data.CurVersionId <= 0 || !IsValidVersion(data.CurVersionId, tables))
            {
                data.CurVersionId = tables.DefaultVersionId;
                changed = true;
            }

            HashSet<int> skillSet = new(data.UnlockedSkills);
            foreach (CommanderBaseSkillUnlockTable unlock in tables.BaseSkillUnlocks.Values)
            {
                if (unlock.Condition == 0 && skillSet.Add(unlock.Id))
                    changed = true;
            }

            for (int level = tables.MinBaseLevel; level <= data.BaseLevel; level++)
            {
                if (tables.BaseLevels.TryGetValue(level, out CommanderBaseLevelTable? row) && row.UnlockSkillIds is { Count: > 0 })
                {
                    foreach (int skillId in row.UnlockSkillIds)
                    {
                        if (skillId > 0 && skillSet.Add(skillId))
                            changed = true;
                    }
                }
            }

            if (changed || skillSet.Count != data.UnlockedSkills.Count)
            {
                List<int> sorted = skillSet.OrderBy(id => id).ToList();
                if (!sorted.SequenceEqual(data.UnlockedSkills))
                {
                    data.UnlockedSkills = sorted;
                    changed = true;
                }
            }

            if (data.CurVersionId > 0)
            {
                CommanderPeakDataState? curPeak = data.PeakDataList.FirstOrDefault(p => p.VersionId == data.CurVersionId);
                if (curPeak is null)
                {
                    data.PeakDataList.Add(CreateDefaultPeakState(data.CurVersionId, tables));
                    changed = true;
                }

                if (!data.SupplyByVersion.ContainsKey(data.CurVersionId))
                {
                    data.SupplyByVersion[data.CurVersionId] = 0;
                    changed = true;
                }
            }

            foreach (CommanderPeakDataState peak in data.PeakDataList)
            {
                int expectedTotal = GetPeakTotalPoints(peak.VersionId, peak.PeakLevel, tables);
                if (peak.TotalPoints != expectedTotal)
                {
                    peak.TotalPoints = expectedTotal;
                    changed = true;
                }
                int expectedUsed = ComputeUsedPoints(peak.VersionId, peak.ModuleLevels, tables);
                if (peak.UsedPoints != expectedUsed)
                {
                    peak.UsedPoints = expectedUsed;
                    changed = true;
                }
            }

            return changed;
        }

        private static CommanderPeakDataState CreateDefaultPeakState(int versionId, CommanderTableCache tables) => new()
        {
            VersionId = versionId,
            PeakLevel = 0,
            PeakExp = 0,
            TotalPoints = GetPeakTotalPoints(versionId, 0, tables),
            UsedPoints = 0,
            ModuleLevels = new Dictionary<int, int>()
        };

        private static CommanderPeakDataState GetOrCreatePeakState(CommanderData data, int versionId, CommanderTableCache tables)
        {
            CommanderPeakDataState? peak = data.PeakDataList.FirstOrDefault(p => p.VersionId == versionId);
            if (peak is null)
            {
                peak = CreateDefaultPeakState(versionId, tables);
                data.PeakDataList.Add(peak);
            }
            return peak;
        }

        private static int ValidateSkillUnlock(Player player, CommanderData data, int skillId, CommanderTableCache tables)
        {
            if (tables.BaseSkillUnlocks.TryGetValue(skillId, out CommanderBaseSkillUnlockTable? unlockCfg))
            {
                if (unlockCfg.Condition > 0 && !EvaluateCondition(player, data, unlockCfg.Condition, tables))
                    return CodeSkillCannotUnlock;
                return CodeSuccess;
            }

            if (tables.BonusSkillUnlockLevel.TryGetValue(skillId, out int requiredLevel))
            {
                return data.BaseLevel >= requiredLevel ? CodeSuccess : CodeLevelNotEnough;
            }

            return CodeSkillCannotUnlock;
        }

        internal static bool CheckCondition(Player player, int conditionId) =>
            EvaluateCondition(player, LoadOrCreateDataForTransaction(player), conditionId, Tables.Value);

        private static bool EvaluateCondition(Player player, CommanderData data, int conditionId, CommanderTableCache tables)
        {
            if (conditionId <= 0)
                return true;

            if (tables.Conditions.TryGetValue(conditionId, out ConditionTable? cond))
            {
                List<int> p = cond.Params ?? [];
                int P(int index) => index < p.Count ? p[index] : 0;

                switch (cond.Type)
                {
                    case ConditionTypeCommanderBaseLevel:
                        return data.BaseLevel >= P(0);

                    case ConditionTypeQuestObjectiveFinish:
                        return IsBigWorldQuestNodeFinished(player, P(0), P(1));

                    case 10101:
                        return player.PlayerData.Level >= P(0);

                    case 10117:
                        return SessionExtensions.IsHonorLevelOpen(player) && Math.Max(1, player.PlayerData.HonorLevel) >= P(0);
                }
            }

            if (BigWorldConditionService.Exists(conditionId))
                return BigWorldConditionService.Check(player, conditionId);

            return false;
        }

        private static bool IsBigWorldQuestNodeFinished(Player player, int questId, int nodeId)
        {
            if (questId <= 0)
                return false;

            if (nodeId > 0
                && BigWorldMainlineData.FindByPlayerId(player.PlayerData.Id) is { } mainline
                && mainline.FinishedBtNodes.TryGetValue(questId, out List<int>? finishedBtNodes)
                && finishedBtNodes.Contains(nodeId))
                return true;

            BigWorldPlayerState state = player.BigWorldState;
            if (state.QuestData.FinishedQuests.Contains(questId))
                return true;

            if (!state.QuestData.ActiveQuests.TryGetValue(questId, out Theatre5DlcQuest? quest) || quest.DynamicData is not { } dyn)
                return false;

            if (dyn.QuestState == QuestStateFinished)
                return true;

            if (nodeId <= 0)
                return false;

            if (dyn.FinishedObjectiveIds.Contains(nodeId))
                return true;

            foreach (Theatre5DlcQuestStep step in dyn.Steps.Values)
            {
                if (step.Objectives.TryGetValue(nodeId, out Theatre5DlcQuestStepObjective? objective)
                    && objective.ObjectiveState == ObjectiveStateFinished)
                    return true;
            }

            return false;
        }

        private static bool IsValidVersion(int versionId, CommanderTableCache tables) =>
            versionId > 0 && (tables.PeakLevelsByVersion.ContainsKey(versionId) || tables.ModulesByVersion.ContainsKey(versionId));

        private static bool TryGetModuleLevels(
            int versionId,
            int moduleId,
            CommanderTableCache tables,
            out Dictionary<int, CommanderModuleTable>? levelMap,
            out int maxLevel)
        {
            levelMap = null;
            maxLevel = 0;
            if (!tables.ModulesByVersion.TryGetValue(versionId, out var versionModules))
                return false;
            if (!versionModules.TryGetValue(moduleId, out levelMap))
                return false;
            maxLevel = tables.ModuleMaxLevelByVersion.GetValueOrDefault(versionId)?.GetValueOrDefault(moduleId, 0) ?? 0;
            return true;
        }

        private static int GetPeakTotalPoints(int versionId, int peakLevel, CommanderTableCache tables)
        {
            if (!tables.PeakTotalPointsByVersion.TryGetValue(versionId, out Dictionary<int, int>? pointsMap))
                return 0;
            if (pointsMap.TryGetValue(peakLevel, out int exact))
                return exact;
            int maxKnown = tables.MaxPeakLevelByVersion.GetValueOrDefault(versionId, 0);
            if (peakLevel > maxKnown && pointsMap.TryGetValue(maxKnown, out int capped))
                return capped;
            return 0;
        }

        private static int ComputeUsedPoints(int versionId, Dictionary<int, int> moduleLevels, CommanderTableCache tables)
        {
            if (!tables.ModulesByVersion.TryGetValue(versionId, out var versionModules))
                return 0;

            int total = 0;
            foreach ((int moduleId, int level) in moduleLevels)
            {
                if (level <= 0 || !versionModules.TryGetValue(moduleId, out var levelMap))
                    continue;
                for (int step = 1; step <= level; step++)
                {
                    if (levelMap.TryGetValue(step, out CommanderModuleTable? cfg))
                        total += cfg.CostPoints;
                }
            }
            return total;
        }

        public static BigWorldCommanderData ToDto(CommanderData data) => new()
        {
            BaseLevel = data.BaseLevel,
            BaseExp = data.BaseExp,
            UnlockedSkills = data.UnlockedSkills.ToList(),
            CurVersionId = data.CurVersionId,
            PeakDataList = data.PeakDataList.Select(ToPeakDto).ToList(),
            SupplyByVersion = new Dictionary<int, int>(data.SupplyByVersion)
        };

        public static BigWorldCommanderPeakData ToPeakDto(CommanderPeakDataState peak) => new()
        {
            VersionId = peak.VersionId,
            PeakLevel = peak.PeakLevel,
            PeakExp = peak.PeakExp,
            TotalPoints = peak.TotalPoints,
            UsedPoints = peak.UsedPoints,
            ModuleLevels = new Dictionary<int, int>(peak.ModuleLevels)
        };
    }
}
