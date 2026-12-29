using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson;
using MongoDB.Driver;
using AscNet.Logging;
using AscNet.Common.MsgPack;
using MongoDB.Bson.Serialization.Options;
using AscNet.Common.Util;
using AscNet.Table.V2.share.headportrait;

namespace AscNet.Common.Database
{
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    public class ArenaForgePbRecord
    {
        [BsonElement("best_time_ms")]
        public long BestTimeMs { get; set; }

        [BsonElement("best_point")]
        public int BestPoint { get; set; }

        [BsonElement("clears")]
        public int Clears { get; set; }

        [BsonElement("last_clear_unix")]
        public long LastClearUnix { get; set; }
    }

    public class MissionProgressState
    {
        [BsonElement("condition_counters")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, int> ConditionCounters { get; set; } = new();

        // Business-day spend counters for source TaskTimeLimit.DayTaskId tasks; cleared on daily rollover.
        [BsonElement("day_task_condition_counters")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, int> DayTaskConditionCounters { get; set; } = new();

        [BsonElement("claimed_task_ids")]
        public List<int> ClaimedTaskIds { get; set; } = new();

        [BsonElement("new_player_reward_records")]
        public List<int> NewPlayerRewardRecords { get; set; } = new();

        [BsonElement("newbie_reward_records")]
        public List<int> NewbieRewardRecords { get; set; } = new();

        [BsonElement("weekly_task_activeness_progress")]
        public List<int> WeeklyTaskActivenessProgress { get; set; } = new();

        [BsonElement("newbie_honor_reward")]
        public bool NewbieHonorReward { get; set; }

        [BsonElement("daily_reset_day")]
        public long DailyResetDay { get; set; } = -1;

        [BsonElement("weekly_reset_week")]
        public long WeeklyResetWeek { get; set; } = -1;

        // 0 = periods persisted with the legacy UTC-midnight formula; 1 = Config.tsv DailyResetTimestamp based.
        [BsonElement("reset_epoch")]
        public int ResetEpoch { get; set; }
    }

    public class BossSingleHistoryRecordState
    {
        [BsonElement("stage_id")]
        public int StageId { get; set; }

        [BsonElement("score")]
        public int Score { get; set; }

        [BsonElement("characters")]
        public List<int> Characters { get; set; } = new();

        [BsonElement("partners")]
        public List<int> Partners { get; set; } = new();

        [BsonElement("is_tainted")]
        public bool IsTainted { get; set; }
    }

    public class BossSingleChallengeHistoryRecordState
    {
        [BsonElement("stage_id")]
        public int StageId { get; set; }

        [BsonElement("score")]
        public int Score { get; set; }

        [BsonElement("characters")]
        public List<int> Characters { get; set; } = new();

        [BsonElement("partners")]
        public List<int> Partners { get; set; } = new();

        [BsonElement("buff_group")]
        public int BuffGroup { get; set; }

        [BsonElement("buff_choices")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, int> BuffChoices { get; set; } = new();
    }

    public class BossSingleStageRecordState
    {
        [BsonElement("stage_id")]
        public int StageId { get; set; }

        [BsonElement("score")]
        public int Score { get; set; }

        [BsonElement("characters")]
        public List<int> Characters { get; set; } = new();

        [BsonElement("is_use_auto_fight")]
        public bool IsUseAutoFight { get; set; }

        [BsonElement("max_score")]
        public int MaxScore { get; set; }

        [BsonElement("max_characters")]
        public List<int> MaxCharacters { get; set; } = new();

        [BsonElement("max_partners")]
        public List<int> MaxPartners { get; set; } = new();
    }

    [BsonIgnoreExtraElements]
    public class ArenaAreaLineupRecord
    {
        [BsonElement("area_id")]
        public int AreaId { get; set; }

        [BsonElement("point")]
        public int Point { get; set; }

        [BsonElement("select_environment")]
        public int SelectEnvironment { get; set; }

        [BsonElement("character_list")]
        public List<int> CharacterList { get; set; } = new();

        [BsonElement("head_fashion_ids")]
        public List<int> HeadFashionIds { get; set; } = new();

        [BsonElement("head_fashion_types")]
        public List<int> HeadFashionTypes { get; set; } = new();

        [BsonElement("ability_list")]
        public List<int> AbilityList { get; set; } = new();

        [BsonElement("partner_list")]
        public List<int> PartnerList { get; set; } = new();

        [BsonElement("quality_list")]
        public List<int> QualityList { get; set; } = new();
    }

    public class SimulatedBattlefieldState
    {
        [BsonElement("arena_joined")]
        public bool ArenaJoined { get; set; }

        [BsonElement("arena_activity_no")]
        public int ArenaActivityNo { get; set; }

        [BsonElement("arena_challenge_id")]
        public int ArenaChallengeId { get; set; }

        [BsonElement("arena_level")]
        public int ArenaLevel { get; set; }

        // /warzone fluctuation: 0 = off (tier-scaled levels only); 1..3850 further scales NPC levels by level/385.
        [BsonElement("arena_fluctuation_level")]
        public int ArenaFluctuationLevel { get; set; }

        // /warzone zone|set: AreaStage id forced into the active zone list; 0 = automatic weekly selection.
        [BsonElement("arena_zone_override_area_id")]
        public int ArenaZoneOverrideAreaId { get; set; }

        [BsonElement("arena_tainted_activity_no")]
        public int ArenaTaintedActivityNo { get; set; }

        [BsonElement("arena_tier_overridden")]
        public bool ArenaTierOverridden { get; set; }

        [BsonElement("arena_clean_level")]
        public int ArenaCleanLevel { get; set; }

        [BsonElement("arena_clean_contribute_score")]
        public int ArenaCleanContributeScore { get; set; }

        [BsonElement("arena_clean_protected_score")]
        public int ArenaCleanProtectedScore { get; set; }

        [BsonElement("arena_clean_tier_suspended")]
        public bool ArenaCleanTierSuspended { get; set; }

        [BsonElement("arena_join_activity")]
        public int ArenaJoinActivity { get; set; }

        [BsonElement("arena_point")]
        public int ArenaPoint { get; set; }

        [BsonElement("arena_last_point_time")]
        public long ArenaLastPointTime { get; set; }

        [BsonElement("arena_area_max_points")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, int> ArenaAreaMaxPoints { get; set; } = new();

        [BsonElement("arena_stage_max_points")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<uint, int> ArenaStageMaxPoints { get; set; } = new();

        // Fight-recorded per-wave lists (FightSettleResult.StringToListIntRecord WaveCostTimes/TimePointScore) of
        // the area's best-point run, keyed "AreaId:StageId" (areas can share a StageId), echoed back through PreFight StageParams.
        [BsonElement("arena_area_stage_best_records")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<string, Dictionary<string, List<int>>> ArenaAreaStageBestRecords { get; set; } = new();

        [BsonElement("arena_area_lineups")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, ArenaAreaLineupRecord> ArenaAreaLineups { get; set; } = new();

        [BsonElement("arena_distribute_max_points")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, int> ArenaDistributeMaxPoints { get; set; } = new();

        [BsonElement("arena_contribute_score")]
        public int ArenaContributeScore { get; set; }

        [BsonElement("arena_protected_score")]
        public int ArenaProtectedScore { get; set; }

        [BsonElement("boss_activity_no")]
        public int BossActivityNo { get; set; }

        [BsonElement("boss_rank_platform")]
        public int BossRankPlatform { get; set; }

        [BsonElement("boss_normal_tainted_activity_no")]
        public int BossNormalTaintedActivityNo { get; set; }

        [BsonElement("boss_challenge_tainted_activity_no")]
        public int BossChallengeTaintedActivityNo { get; set; }

        [BsonElement("boss_tier_overridden")]
        public bool BossTierOverridden { get; set; }

        [BsonElement("boss_clean_activity_no")]
        public int BossCleanActivityNo { get; set; }

        [BsonElement("boss_clean_level_type")]
        public int BossCleanLevelType { get; set; }

        [BsonElement("boss_clean_old_level_type")]
        public int BossCleanOldLevelType { get; set; }

        [BsonElement("boss_clean_max_score")]
        public int BossCleanMaxScore { get; set; }

        [BsonElement("boss_old_level_type")]
        public int BossOldLevelType { get; set; }

        [BsonElement("boss_level_type")]
        public int BossLevelType { get; set; }

        [BsonElement("boss_list_options")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, List<int>> BossListOptions { get; set; } = new();

        [BsonElement("boss_list")]
        public List<int> BossList { get; set; } = new();

        [BsonElement("boss_max_score")]
        public int BossMaxScore { get; set; }

        [BsonElement("boss_total_score")]
        public int BossTotalScore { get; set; }

        [BsonElement("boss_current_total_score")]
        public int BossCurrentTotalScore { get; set; }

        [BsonElement("boss_challenge_count")]
        public int BossChallengeCount { get; set; }

        [BsonElement("boss_challenge_reset_day")]
        public long BossChallengeResetDay { get; set; } = -1;

        [BsonElement("boss_auto_fight_count")]
        public int BossAutoFightCount { get; set; }

        [BsonElement("boss_character_points")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, int> BossCharacterPoints { get; set; } = new();

        [BsonElement("boss_history")]
        public List<BossSingleHistoryRecordState> BossHistory { get; set; } = new();
 
        [BsonElement("boss_challenge_history")]
        public List<BossSingleChallengeHistoryRecordState> BossChallengeHistory { get; set; } = new();

        [BsonElement("boss_challenge_selected_section")]
        public int BossChallengeSelectedSection { get; set; }

        [BsonElement("boss_challenge_selected_feature_group")]
        public int BossChallengeSelectedFeatureGroup { get; set; }

        [BsonElement("boss_challenge_delete_record_time")]
        public long BossChallengeDeleteRecordTime { get; set; }

        [BsonElement("boss_stage_records")]
        public List<BossSingleStageRecordState> BossStageRecords { get; set; } = new();

        [BsonElement("boss_reset_stage_ids")]
        public List<int> BossResetStageIds { get; set; } = new();

        [BsonElement("boss_normal_stage_teams")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, List<int>> BossNormalStageTeams { get; set; } = new();

        [BsonElement("boss_trial_scores")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, int> BossTrialScores { get; set; } = new();

        [BsonElement("boss_bestiary_scores")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, int> BossBestiaryScores { get; set; } = new();

        [BsonElement("boss_last_score_time")]
        public long BossLastScoreTime { get; set; }

        [BsonElement("boss_claimed_reward_ids")]
        public List<int> BossClaimedRewardIds { get; set; } = new();

        [BsonElement("repeat_challenge_activity_id")]
        public int RepeatChallengeActivityId { get; set; }

        [BsonElement("repeat_challenge_level")]
        public int RepeatChallengeLevel { get; set; } = 1;

        [BsonElement("repeat_challenge_exp")]
        public int RepeatChallengeExp { get; set; }

        [BsonElement("repeat_challenge_cleared")]
        public bool RepeatChallengeCleared { get; set; }

        [BsonElement("repeat_challenge_claimed_reward_ids")]
        public List<int> RepeatChallengeClaimedRewardIds { get; set; } = new();
    }

    public class MedalUnlockState
    {
        [BsonElement("id")]
        public int Id { get; set; }

        [BsonElement("time")]
        public long Time { get; set; }

        [BsonElement("keep_time")]
        public long KeepTime { get; set; }
    }

    public class ChatBoardUnlockState
    {
        [BsonElement("id")]
        public long Id { get; set; }

        [BsonElement("get_time")]
        public long GetTime { get; set; }

        [BsonElement("end_time")]
        public long EndTime { get; set; }
    }


    public partial class Player
    {
        public static IMongoCollection<Player> collection = Common.db.GetCollection<Player>("players");
        private static readonly Logger log = new(typeof(Player), LogLevel.WARN, LogLevel.WARN);

        public static void EnsureIndexes()
        {
            Task.WhenAll(
                Task.Run(() =>
                {
                    EnsureUniqueIndex(Account.collection, new CreateIndexModel<Account>(
                        Builders<Account>.IndexKeys.Ascending(account => account.Username),
                        new CreateIndexOptions { Name = "accounts_username", Unique = true }));
                    Account.collection.Indexes.CreateOne(new CreateIndexModel<Account>(
                        Builders<Account>.IndexKeys.Ascending(account => account.Token),
                        new CreateIndexOptions { Name = "accounts_token" }));
                    EnsureUniqueIndex(Account.collection, new CreateIndexModel<Account>(
                        Builders<Account>.IndexKeys.Ascending(account => account.Uid),
                        new CreateIndexOptions { Name = "accounts_uid", Unique = true }));
                }),
                Task.Run(() =>
                {
                    EnsureUniqueIndex(collection, new CreateIndexModel<Player>(
                        Builders<Player>.IndexKeys.Ascending(player => player.PlayerData.Id),
                        new CreateIndexOptions { Name = "players_player_data_id", Unique = true }));
                    collection.Indexes.CreateMany(
                    [
                        new CreateIndexModel<Player>(Builders<Player>.IndexKeys.Ascending(player => player.Token),
                            new CreateIndexOptions { Name = "players_token" }),
                        new CreateIndexModel<Player>(
                            Builders<Player>.IndexKeys
                                .Ascending(player => player.Theatre6.Pvp.AuthorizedSeasonId)
                                .Ascending(player => player.Theatre6.Pvp.InitializedSeasonId)
                                .Descending(player => player.Theatre6.Pvp.Score)
                                .Ascending(player => player.PlayerData.Id),
                            new CreateIndexOptions
                            {
                                Name = "theatre6_pvp_season_score_player",
                                Sparse = true
                            }),
                        new CreateIndexModel<Player>(
                            // Multikey index for the cross-player defence outbox lookup, which is an ElemMatch on
                            // Theatre6.Pvp.PendingDefenseOutcomes.DefenderId. The key is the stored BSON path
                            // because it addresses an array element field, and nobody's request path should scan
                            // every player document to find the outcomes addressed to them.
                            Builders<Player>.IndexKeys.Ascending("theatre6.pvp.pending_defense_outs.defender_id"),
                            new CreateIndexOptions
                            {
                                Name = "theatre6_pvp_pending_defense_defender",
                                Sparse = true
                            })
                    ]);
                }),
                Task.Run(() => EnsureUniqueIndex(Character.collection, new CreateIndexModel<Character>(
                    Builders<Character>.IndexKeys.Ascending(character => character.Uid),
                    new CreateIndexOptions { Name = "characters_uid", Unique = true }))),
                Task.Run(() => EnsureUniqueIndex(Inventory.collection, new CreateIndexModel<Inventory>(
                    Builders<Inventory>.IndexKeys.Ascending(inventory => inventory.Uid),
                    new CreateIndexOptions { Name = "inventory_uid", Unique = true }))),
                Task.Run(() => EnsureUniqueIndex(Stage.collection, new CreateIndexModel<Stage>(
                    Builders<Stage>.IndexKeys.Ascending(stage => stage.Uid),
                    new CreateIndexOptions { Name = "stages_uid", Unique = true }))),
                Task.Run(BossInshotRankEntry.EnsureIndexes),
                Task.Run(TransfiniteTowerRankEntry.EnsureIndexes),
                Task.Run(SameColorGameRankEntry.EnsureIndexes),
                Task.Run(Guild.EnsureIndexes)).GetAwaiter().GetResult();
        }

        private static void EnsureUniqueIndex<T>(IMongoCollection<T> target, CreateIndexModel<T> model)
        {
            string indexName = model.Options?.Name
                ?? throw new ArgumentException("Unique index must specify a name.", nameof(model));

            try
            {
                CreateUniqueIndexWithDedup(target, model, indexName);
            }
            catch (MongoCommandException ex) when (ex.Code is 85 or 86) // IndexOptionsConflict / IndexKeySpecsConflict
            {
                BsonDocument? existing = target.Indexes.List().ToList()
                    .FirstOrDefault(doc => doc.TryGetValue("name", out BsonValue? name) && name.IsString && name.AsString == indexName);
                if (existing is null || existing.GetValue("unique", false).ToBoolean())
                    throw;

                try
                {
                    target.Indexes.DropOne(indexName);
                }
                catch (MongoCommandException dropEx) when (dropEx.Code == 27) // IndexNotFound
                {
                    // Another startup process already dropped the legacy non-unique index.
                }

                CreateUniqueIndexWithDedup(target, model, indexName);
            }
        }

        private static void CreateUniqueIndexWithDedup<T>(IMongoCollection<T> target, CreateIndexModel<T> model, string indexName)
        {
            try
            {
                target.Indexes.CreateOne(model);
            }
            catch (MongoCommandException ex) when (ex.Code == 11000)
            {
                DeduplicateForUniqueIndex(target, model, indexName);
                try
                {
                    target.Indexes.CreateOne(model);
                }
                catch (MongoCommandException retryEx) when (retryEx.Code == 11000)
                {
                    log.Error(
                        $"Cannot create unique index '{indexName}' on '{target.CollectionNamespace.CollectionName}' after automatic deduplication.",
                        retryEx);
                    throw;
                }
            }
        }

        private static void DeduplicateForUniqueIndex<T>(IMongoCollection<T> target, CreateIndexModel<T> model, string indexName)
        {
            BsonDocument renderedKeys = model.Keys.Render(target.DocumentSerializer, target.Settings.SerializerRegistry);
            string[] keyFields = renderedKeys.Names.ToArray();
            if (keyFields.Length == 0)
                throw new InvalidOperationException($"Unique index '{indexName}' has no key fields.");

            string collectionName = target.CollectionNamespace.CollectionName;
            string backupCollectionName = $"{collectionName}_duplicates_backup";
            IMongoCollection<BsonDocument> rawCollection = target.Database.GetCollection<BsonDocument>(collectionName);
            IMongoCollection<BsonDocument> backupCollection = target.Database.GetCollection<BsonDocument>(backupCollectionName);

            List<BsonDocument> allDocs = rawCollection.Find(FilterDefinition<BsonDocument>.Empty).ToList();
            int archivedCount = 0;

            foreach (IGrouping<BsonArray, BsonDocument> group in allDocs.GroupBy(doc => ExtractIndexKey(doc, keyFields)))
            {
                List<BsonDocument> docs = group.ToList();
                if (docs.Count <= 1)
                    continue;

                // Keep the largest document (active save) and break ties by oldest _id.
                List<BsonDocument> duplicates = docs
                    .Select(doc => (Doc: doc, Size: doc.ToBson().Length, Id: doc.GetValue("_id", BsonNull.Value)))
                    .OrderByDescending(entry => entry.Size)
                    .ThenBy(entry => entry.Id)
                    .Skip(1)
                    .Select(entry => entry.Doc)
                    .ToList();

                foreach (BsonDocument duplicate in duplicates)
                {
                    if (!duplicate.TryGetValue("_id", out BsonValue? duplicateId))
                        continue;

                    BsonDocument backupDoc = (BsonDocument)duplicate.DeepClone();
                    backupDoc["archived_at"] = DateTime.UtcNow;
                    backupDoc["source_index"] = indexName;

                    FilterDefinition<BsonDocument> idFilter = Builders<BsonDocument>.Filter.Eq("_id", duplicateId);
                    backupCollection.ReplaceOne(idFilter, backupDoc, new ReplaceOptions { IsUpsert = true });
                    rawCollection.DeleteOne(idFilter);
                    archivedCount++;
                }
            }

            log.Warn(
                $"Archived and removed {archivedCount} duplicate document(s) from '{collectionName}' while upgrading unique index '{indexName}' (backup collection: '{backupCollectionName}').");
        }

        private static BsonArray ExtractIndexKey(BsonDocument document, string[] keyFields)
        {
            BsonArray key = new(keyFields.Length);
            foreach (string field in keyFields)
            {
                BsonValue value = GetBsonPathValue(document, field);
                if (value.IsInt32)
                    value = new BsonInt64(value.AsInt32);
                key.Add(value);
            }
            return key;
        }

        private static BsonValue GetBsonPathValue(BsonDocument document, string fieldPath)
        {
            BsonValue current = document;
            foreach (string segment in fieldPath.Split('.'))
            {
                if (current is not BsonDocument currentDoc || !currentDoc.TryGetValue(segment, out BsonValue? next))
                    return BsonNull.Value;
                current = next;
            }
            return current;
        }

        public static Player FromPlayerId(long id)
        {
            return collection.Find(Builders<Player>.Filter.Eq(x => x.PlayerData.Id, id)).FirstOrDefault() ?? Create(id);
        }

        public static Player? TryFromPlayerId(long id)
        {
            try
            {
                return collection.Find(x => x.PlayerData.Id == id).FirstOrDefault();
            }
            catch (Exception ex)
            {
                log.Warn($"Player lookup failed for id {id}; falling back to minimal player info.", ex);
                return null;
            }
        }

        public static Player? FromToken(string token)
        {
            return collection.Find(Builders<Player>.Filter.Eq(x => x.Token, token)).FirstOrDefault();
        }

        private static Player Create(long id)
        {
            List<HeadPortraitTable> initialHeads = TableReaderV2.Parse<HeadPortraitTable>()
                .Where(head => head.IsInit == 1)
                .ToList();
            int initialPortraitId = initialHeads
                .Where(head => head.Type == 1)
                .MaxBy(head => head.Priority)?.Id ?? 0;
            Player player = new()
            {
                Token = Guid.NewGuid().ToString(),
                PlayerData = new()
                {
                    Id = id,
                    Name = $"Commandant{id}",
                    Level = 1,
                    Sign = "",
                    DisplayCharId = 1021001,
                    DisplayCharIdList = new() { 1021001 },
                    Birthday = null,
                    Gender = 0,
                    HonorLevel = 1,
                    ServerId = "1",
                    CurrTeamId = 1,
                    CurrHeadPortraitId = initialPortraitId,
                    CurrHeadFrameId = 0,
                    CurrMedalId = 0,
                    CurrentChatBoardId = 25000001,
                    AppearanceSettingInfo = new()
                    {
                        TitleType = 1,
                        CharacterType = 1,
                        FashionType = 1,
                        WeaponFashionType = 1,
                        DormitoryType = 1
                    },
                    CreateTime = DateTimeOffset.Now.ToUnixTimeSeconds(),
                    LastLoginTime = DateTimeOffset.Now.ToUnixTimeSeconds(),
                    ChangeGenderTime = 0,
                    Flags = 1,
                    NewPlayerTaskActiveDay = 0
                },
                HeadPortraits = new(),
                TeamGroups = new()
                {
                    {1, new TeamGroupDatum()
                    {
                        TeamType = 1,
                        TeamId = 1,
                        CaptainPos = 1,
                        FirstFightPos = 1,
                        TeamData = new()
                        {
                            {1, 1021001},
                            {2, 0},
                            {3, 0}
                        },
                        TeamName = null
                    }}
                },
                FubenMainLineData = new(),
            };
            foreach (HeadPortraitTable head in initialHeads)
                player.AddHead(head.Id);
            
            try
            {
                collection.InsertOne(player);
                return player;
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                Player? existing = collection.Find(x => x.PlayerData.Id == id).FirstOrDefault();
                if (existing is not null)
                    return existing;
                throw;
            }
        }

        public void AddHead(int id)
        {
            if (HeadPortraits.Any(head => head.Id == id))
                return;

            HeadPortraits.Add(new()
            {
                Id = id,
                LeftCount = 1,
                BeginTime = DateTimeOffset.Now.ToUnixTimeSeconds()
            });
        }

        public bool AddTreasure(int id)
        {
            if (FubenMainLineData.TreasureData.Contains(id))
            {
                return false;
            }

            FubenMainLineData.TreasureData.Add(id);
            return true;
        }

        public bool AddMainLine2MainTreasure(int mainId, int treasureIdx)
        {
            FubenMainLine2Data ??= new();
            MainLine2MainDatum? mainData = FubenMainLine2Data.MainDatas.FirstOrDefault(x => x.Id == mainId);
            if (mainData is null)
            {
                mainData = new MainLine2MainDatum
                {
                    Id = mainId
                };
                FubenMainLine2Data.MainDatas.Add(mainData);
            }

            if (mainData.MainTreasureIdxs.Contains(treasureIdx))
            {
                return false;
            }

            mainData.MainTreasureIdxs.Add(treasureIdx);
            mainData.MainTreasureIdxs.Sort();
            return true;
        }

        public bool AddGatherReward(int id)
        {
            if (GatherRewards.Contains(id))
            {
                return false;
            }

            GatherRewards.Add(id);
            return true;
        }

        public bool NormalizeTeamPrefabs()
        {
            List<TeamPrefabData> normalized = (TeamPrefabs ?? [])
                .OfType<TeamPrefabData>()
                .ToList();
            bool changed = TeamPrefabs is null || normalized.Count != TeamPrefabs.Count;
            if (changed)
                TeamPrefabs = normalized;
            return changed;
        }
        public bool NormalizeEquipReferences(IReadOnlySet<uint> ownedEquipIds)
        {
            bool changed = NormalizeTeamPrefabs();
            foreach (TeamPrefabData teamPrefab in TeamPrefabs)
            {
                if (teamPrefab.EquipData is null)
                {
                    teamPrefab.EquipData = new();
                    changed = true;
                    continue;
                }

                foreach (TeamPrefabEquipData? equipData in teamPrefab.EquipData.Values)
                {
                    if (equipData is null)
                        continue;

                    if (equipData.EquipDataDict is null)
                    {
                        equipData.EquipDataDict = new();
                        changed = true;
                        continue;
                    }

                    foreach (int position in equipData.EquipDataDict
                        .Where(entry => entry.Value is null || !ownedEquipIds.Contains(entry.Value.EquipId))
                        .Select(entry => entry.Key)
                        .ToList())
                    {
                        equipData.EquipDataDict.Remove(position);
                        changed = true;
                    }
                }
            }

            List<EquipChipGroupData> chipGroups = (EquipChipGroups ?? [])
                .OfType<EquipChipGroupData>()
                .ToList();
            if (EquipChipGroups is null || chipGroups.Count != EquipChipGroups.Count)
            {
                EquipChipGroups = chipGroups;
                changed = true;
            }

            foreach (EquipChipGroupData group in EquipChipGroups)
            {
                if (group.ChipIdList is null)
                {
                    group.ChipIdList = new();
                    changed = true;
                    continue;
                }

                int removed = group.ChipIdList.RemoveAll(chipId =>
                    chipId <= 0 || !ownedEquipIds.Contains((uint)chipId));
                changed |= removed > 0;
            }

            return changed;
        }

        public bool IsEquipInChipGroup(uint equipId)
        {
            return equipId != 0 && (EquipChipGroups ?? []).Any(group =>
                group?.ChipIdList?.Any(chipId => chipId > 0 && (uint)chipId == equipId) == true);
        }


        public bool IsEquipInTeamPrefab(uint equipId)
        {
            if (equipId == 0)
                return false;

            foreach (TeamPrefabData? teamPrefab in TeamPrefabs ?? [])
            {
                if (teamPrefab?.EquipData is null)
                    continue;

                foreach (TeamPrefabEquipData? equipData in teamPrefab.EquipData.Values)
                {
                    if (equipData?.EquipDataDict?.Values.Any(equip => equip?.EquipId == equipId) == true)
                        return true;
                }
            }

            return false;
        }

        [BsonIgnore]
        private int _deferSaveDepth;

        [BsonIgnore]
        private volatile bool _hasDeferredSave;

        [BsonIgnore]
        public bool HasDeferredSave => _hasDeferredSave;

        public DeferredSaveScope BeginDeferredSave()
        {
            Interlocked.Increment(ref _deferSaveDepth);
            return new DeferredSaveScope(this);
        }

        private void EndDeferredSave()
        {
            while (true)
            {
                int current = Volatile.Read(ref _deferSaveDepth);
                if (current <= 0)
                    return;
                if (Interlocked.CompareExchange(ref _deferSaveDepth, current - 1, current) == current)
                    return;
            }
        }

        public void FlushDeferredSave()
        {
            if (_hasDeferredSave && Volatile.Read(ref _deferSaveDepth) == 0)
                SaveImmediate();
        }

        public void DiscardDeferredSave()
        {
            _hasDeferredSave = false;
        }

        public sealed class DeferredSaveScope : IDisposable
        {
            private Player? _player;

            internal DeferredSaveScope(Player player) => _player = player;

            public void Dispose()
            {
                Player? player = Interlocked.Exchange(ref _player, null);
                player?.EndDeferredSave();
            }
        }

        public void Save()
        {
            if (Volatile.Read(ref _deferSaveDepth) > 0)
            {
                _hasDeferredSave = true;
                return;
            }
            SaveImmediate();
        }

        private void SaveImmediate()
        {
            if (DryRun.Active)
                return;
            ReplaceOneResult result = collection.ReplaceOne(Builders<Player>.Filter.Eq(x => x.Id, Id), this);
            // Only clear dirty/retry flags once the write is acknowledged and matched the document.
            if (result.IsAcknowledged && result.MatchedCount > 0)
            {
                _hasDeferredSave = false;
                if (DrawState is not null)
                    DrawState.HasUnsavedPityRounds = false;
            }
        }

        public void SaveChecked()
        {
            if (DryRun.Active)
                return;
            ReplaceOneResult result = collection.ReplaceOne(
                Builders<Player>.Filter.Eq(x => x.Id, Id),
                this);
            if (!result.IsAcknowledged || result.MatchedCount != 1)
            {
                string matchCount = result.IsAcknowledged ? result.MatchedCount.ToString() : "unacknowledged";
                throw new MongoException($"Player save for id {PlayerData.Id} matched {matchCount} documents.");
            }
            _hasDeferredSave = false;
            if (DrawState is not null) DrawState.HasUnsavedPityRounds = false;
        }

        [BsonId]
        public ObjectId Id { get; set; }

        [BsonElement("token")]
        [BsonRequired]
        public string Token { get; set; }

        [BsonElement("player_data")]
        [BsonRequired]
        public PlayerData PlayerData { get; set; }

        [BsonElement("head_portraits")]
        [BsonRequired]
        public List<HeadPortraitList> HeadPortraits { get; set; }

        [BsonElement("gather_rewards")]
        public List<int> GatherRewards { get; set; } = [];

        [BsonElement("use_background_id")]
        public int UseBackgroundId { get; set; } = 14000001;

        [BsonElement("use_main_ui_skin_id")]
        public int UseMainUiSkinId { get; set; } = 35000001;

        [BsonElement("owned_main_ui_skin_ids")]
        public List<int> OwnedMainUiSkinIds { get; set; } = [];

        [BsonElement("evolution_head_portrait_received_character_ids")]
        public List<int> EvolutionHeadPortraitReceivedCharacterIds { get; set; } = [];

        [BsonElement("evolution_head_portrait_consumed_effect_character_ids")]
        public List<int> EvolutionHeadPortraitConsumedEffectCharacterIds { get; set; } = [];

        [BsonElement("last_sign_in_time")]
        public long LastSignInTime { get; set; }

        [BsonElement("sign_in_claim_count")]
        public long SignInClaimCount { get; set; }

        [BsonElement("red_point_records")]
        public RedPointRecords RedPointRecords { get; set; } = new();

        [BsonElement("assist_character_id")]
        public int AssistCharacterId { get; set; }

        [BsonElement("unlock_comics")]
        public List<int> UnlockComics { get; set; } = AscNet.Common.ArchiveDefaults.CreateDefaultUnlockedArchiveComics();

        [BsonElement("archive_monster_kills")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, int> ArchiveMonsterKills { get; set; } = new();

        [BsonElement("life_tree_data")]
        public NotifyLifeTreeData LifeTreeData { get; set; } = new();

        [BsonElement("unlocked_medals")]
        public List<MedalUnlockState> UnlockedMedals { get; set; } = new();

        [BsonElement("unlocked_chat_boards")]
        public List<ChatBoardUnlockState> UnlockedChatBoards { get; set; } = new();

        [BsonElement("chat_board_reward_claims")]
        public List<string> ChatBoardRewardClaims { get; set; } = new();

        [BsonElement("purchase_buy_times")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<uint, int> PurchaseBuyTimes { get; set; } = new();

        [BsonElement("shop_buy_times")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<uint, int> ShopBuyTimes { get; set; } = new();
        [BsonElement("shop_reset_periods")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, long> ShopResetPeriods { get; set; } = new();

        [BsonElement("team_groups")]
        [BsonRequired]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, TeamGroupDatum> TeamGroups { get; set; }

        [BsonElement("team_prefabs")]
        public List<TeamPrefabData> TeamPrefabs { get; set; } = new();

        [BsonElement("equip_chip_groups")]
        public List<EquipChipGroupData> EquipChipGroups { get; set; } = new();

        [BsonElement("equip_chip_auto_recycle_site")]
        public ChipRecycleSite EquipChipAutoRecycleSite { get; set; } = new()
        {
            RecycleStar = [1, 2, 3, 4]
        };

        [BsonElement("equip_guide_data")]
        public EquipGuideData EquipGuideData { get; set; } = new();

        [BsonElement("vote_alarm_data")]
        public List<VoteAlarmData> VoteAlarmData { get; set; } = new();

        [BsonElement("fuben_main_line_data")]
        public FubenMainLineData FubenMainLineData { get; set; } = new();

        [BsonElement("mission_progress")]
        public MissionProgressState MissionProgress { get; set; } = new();

        [BsonElement("wheelchair_manual_claimed_plan_ids")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<int, List<int>> WheelchairManualClaimedPlanIds { get; set; } = new();

        [BsonElement("simulated_battlefield")]
        public SimulatedBattlefieldState SimulatedBattlefield { get; set; } = new();

        [BsonElement("big_world_state")]
        public BigWorldPlayerState BigWorldState { get; set; } = new();

        [BsonElement("fuben_main_line2_data")]
        public FubenMainLine2Data FubenMainLine2Data { get; set; } = new();

        [BsonElement("arena_forge_pbs")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<string, ArenaForgePbRecord> ArenaForgePbs { get; set; } = [];

        [BsonElement("key_pad_setting")]
        public PlayerKeyPadSetting? KeyPadSetting { get; set; }

        [BsonElement("mentor")]
        public MentorState? Mentor { get; set; }
    }

    [BsonIgnoreExtraElements]
    public class MentorStudentRecord
    {
        [BsonElement("player_id")]
        public long PlayerId { get; set; }

        [BsonElement("join_time")]
        public long JoinTime { get; set; }

        [BsonElement("reach_time")]
        public long ReachTime { get; set; }

        [BsonElement("is_graduate")]
        public bool IsGraduate { get; set; }

        [BsonElement("graduate_time")]
        public long GraduateTime { get; set; }

        [BsonElement("send_gift_count")]
        public int SendGiftCount { get; set; }

        [BsonElement("claimed_challenge_task_ids")]
        public List<int> ClaimedChallengeTaskIds { get; set; } = new();
    }

    [BsonIgnoreExtraElements]
    public class MentorTaskRecord
    {
        [BsonElement("task_id")]
        public int TaskId { get; set; }

        [BsonElement("status")]
        public int Status { get; set; }

        [BsonElement("reward_id")]
        public int RewardId { get; set; }

        [BsonElement("has_change")]
        public bool HasChange { get; set; }
    }

    [BsonIgnoreExtraElements]
    public class MentorState
    {
        [BsonElement("player_type")]
        public int PlayerType { get; set; }

        [BsonElement("has_graduated")]
        public bool HasGraduated { get; set; }

        [BsonElement("teacher_id")]
        public long TeacherId { get; set; }

        [BsonElement("join_time")]
        public long JoinTime { get; set; }

        [BsonElement("reach_time")]
        public long ReachTime { get; set; }

        [BsonElement("send_gift_count")]
        public int SendGiftCount { get; set; }

        [BsonElement("students")]
        public List<MentorStudentRecord> Students { get; set; } = new();

        [BsonElement("apply_list")]
        public List<MentorApply> ApplyList { get; set; } = new();

        [BsonElement("rejected_apply_cooldowns")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<long, long> RejectedApplyCooldowns { get; set; } = new();

        [BsonElement("daily_apply_count")]
        public int DailyApplyCount { get; set; }

        [BsonElement("daily_apply_day")]
        public long DailyApplyDay { get; set; } = -1;

        [BsonElement("tick_punish_until")]
        public long TickPunishUntil { get; set; }

        [BsonElement("tag")]
        public List<int> Tag { get; set; } = new();

        [BsonElement("online_tag")]
        public List<int> OnlineTag { get; set; } = new();

        [BsonElement("announcement")]
        public string Announcement { get; set; } = string.Empty;

        [BsonElement("has_published_announcement")]
        public bool HasPublishedAnnouncement { get; set; }

        [BsonElement("graduate_student_count")]
        public int GraduateStudentCount { get; set; }

        [BsonElement("stage_reward")]
        public List<int> StageReward { get; set; } = new();

        [BsonElement("weekly_task_reward")]
        public List<int> WeeklyTaskReward { get; set; } = new();

        [BsonElement("daily_change_task_count")]
        public int DailyChangeTaskCount { get; set; }

        [BsonElement("daily_received_task_count")]
        public int DailyReceivedTaskCount { get; set; }

        [BsonElement("weekly_task_complete_count")]
        public int WeeklyTaskCompleteCount { get; set; }

        [BsonElement("weekly_level")]
        public int WeeklyLevel { get; set; }

        [BsonElement("monthly_student_count")]
        public int MonthlyStudentCount { get; set; }

        [BsonElement("monthly_reset_key")]
        public int MonthlyResetKey { get; set; }

        [BsonElement("daily_reset_key")]
        public long DailyResetKey { get; set; } = -1;

        [BsonElement("weekly_reset_key")]
        public long WeeklyResetKey { get; set; } = -1;

        [BsonElement("system_task")]
        public List<MentorTaskRecord> SystemTask { get; set; } = new();

        [BsonElement("weekly_task")]
        public List<MentorTaskRecord> WeeklyTask { get; set; } = new();

        [BsonElement("change_task_cache")]
        [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
        public Dictionary<long, List<int>> ChangeTaskCache { get; set; } = new();

        [BsonElement("message")]
        public MentorMessage? Message { get; set; }

        [BsonElement("weekly_activation")]
        public int WeeklyActivation { get; set; }

        [BsonElement("daily_activation_granted_count")]
        public int DailyActivationGrantedCount { get; set; }

        [BsonElement("mentor_chat_history")]
        public List<MentorChatMessage> MentorChatHistory { get; set; } = new();

        [BsonElement("claimed_student_challenge_rewards")]
        public List<string> ClaimedStudentChallengeRewards { get; set; } = new();
    }
}
