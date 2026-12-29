using AscNet.Common;
using AscNet.Common.Database;
using AscNet.GameServer.Game;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.chat;
using AscNet.Table.V2.share.exhibition;
using AscNet.Table.V2.share.fashion;
using AscNet.Table.V2.share.headportrait;
using AscNet.Table.V2.client.functional;
using AscNet.Table.V2.client.purchase;
using AscNet.Table.V2.client.signin;
using AscNet.Table.V2.share.bigworld.common.course;
using AscNet.Table.V2.share.signin;
using AscNet.Table.V2.share.fuben.bossinshot;
using AscNet.Table.V2.share.fuben.fashionstory;
using AscNet.Table.V2.share.fuben.transfinite;
using AscNet.Table.V2.share.fuben.simulatetrain;
using AscNet.Table.V2.share.miniactivity.dyemerge;
using AscNet.Table.V2.share.miniactivity.hitmouse;
using AscNet.Table.V2.share.theatre6;
using AscNet.Table.V2.client.activitybrief;
using AscNet.Table.V2.client.uimain;
using AscNet.Table.V2.share.fuben.teaching;
using AscNet.Table.V2.share.newactivitycalendar;
using AscNet.Table.V2.share.photomode;
using MessagePack;
using AscNet.Table.V2.share.passport;
using System.Diagnostics;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Handlers
{
    #region MsgPackScheme
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    [MessagePackObject(true)]
    public class ForceLogoutNotify
    {
        public int Code;
    }
    
    [MessagePackObject(true)]
    public class ShutdownNotify
    {
    }

    [MessagePackObject(true)]
    public class SetServerBeanRequest
    {
        public string ServerBean;
    }

    [MessagePackObject(true)]
    public class SetServerBeanResponse
    {
        public int Code;
    }

    [MessagePackObject(true)]
    public class ClientVersionRequest
    {
        public string Version { get; set; } = string.Empty;
    }

    [MessagePackObject(true)]
    public class ClientVersionResponse
    {
        public int Code { get; set; }
        public string Version { get; set; } = string.Empty;
        public bool KickOut { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyChatBoardLoginData
    {
        public long CurrentChatBoardId { get; set; }
        public List<NotifyChatBoardLoginDataChatBoard> ChatBoards { get; set; } = new();

        [MessagePackObject(true)]
        public class NotifyChatBoardLoginDataChatBoard
        {
            public long Id { get; set; }
            public long GetTime { get; set; }
            public long EndTime { get; set; }
        }
    }

    [MessagePackObject(true)]
    public class UseCdKeyRequest
    {
        public string Id;
    }
    
    [MessagePackObject(true)]
    public class UseCdKeyResponse
    {
        [MessagePackObject(true)]
        public class CdKeyRewardGoods
        {
            public RewardType RewardType;
            public int TemplateId;
        }
        
        public int Code;
        public List<CdKeyRewardGoods>? RewardGoods;
    }
    [MessagePackObject(true)]
    public class SyncReadGameNoticeRequest
    {
        public List<RedPointGameNoticeInfo> GameNoticeInfos { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class SyncReadGameNoticeResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class ChangeAssistCharIdRequest
    {
        public int AssistCharId { get; set; }
    }

    [MessagePackObject(true)]
    public class ChangeAssistCharIdResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class UnlockArchiveComicsRequest
    {
        public List<int> Ids { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class UnlockArchiveComicsResponse
    {
        public int Code { get; set; }
        public List<int> SuccessIds { get; set; } = new();
    }

#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    #endregion

    internal partial class AccountModule
    {
        private static readonly Lazy<string> CurrentDocumentVersionValue = new(() =>
        {
            JObject versions = JsonSnapshot.LoadObject("Configs/version_config.json");
            string latestVersion = versions.Properties()
                .Where(property => Version.TryParse(property.Name, out _))
                .MaxBy(property => Version.Parse(property.Name))?.Name
                ?? throw new InvalidDataException("Configs/version_config.json: no application versions.");
            return versions[latestVersion]?.Value<string>("DocumentVersion")
                ?? throw new InvalidDataException($"Configs/version_config.json: {latestVersion} has no DocumentVersion.");
        });
        internal static string CurrentDocumentVersion => CurrentDocumentVersionValue.Value;
        // The handshake document version is the client's own regional build (4.8.12 for every 4.8.0 region today);
        // sessions that never handshook (or sent an empty one) get the shared EN default.
        internal static string DocumentVersionFor(Session session) =>
            string.IsNullOrEmpty(session.ClientDocumentVersion) ? CurrentDocumentVersion : session.ClientDocumentVersion;
        private static readonly long ProcessStartUnixSeconds = ((DateTimeOffset)Process.GetCurrentProcess().StartTime).ToUnixTimeSeconds();
        private static readonly Lazy<int> DailyResetOffsetSeconds = new(() =>
            int.Parse(TableReaderV2.GetOrBuildIndex<AscNet.Table.V2.share.config.ConfigTable, string>("Key", static r => r.Key)["DailyResetTimestamp"].Value));
        private static readonly Lazy<int[]> BigWorldFunctionIdsCache = new(() =>
            TableReaderV2.Parse<SkipFunctionalTable>()
                .Where(row => row.UiName == "SkipToBigWorld" && row.FunctionalId is > 0)
                .Select(row => row.FunctionalId!.Value)
                .Distinct()
                .OrderBy(id => id)
                .ToArray());
        private static readonly Lazy<int[]> BigWorldCourseTimeIdsCache = new(() =>
            TableReaderV2.Parse<BigWorldCourseVersionTable>()
                .Where(row => row.TimeId is > 0)
                .Select(row => row.TimeId)
                .Distinct()
                .OrderBy(id => id)
                .ToArray());
        private static readonly Lazy<int> MonthlyPurchaseUiTypeCache = new(() =>
        {
            HashSet<int> packageIds = TableReaderV2.Parse<PurchasePackageYKUiConfigTable>()
                .Select(package => package.Id).ToHashSet();
            return TableReaderV2.Parse<SignCardTable>()
                .Where(card => card.Param.Count >= 2 && card.Param[0] > 0 && packageIds.Contains(card.Param[1]))
                .Select(card => card.Param[0])
                .Distinct()
                .Single();
        });
        private static readonly Lazy<int[]> FreeBackgroundIdsCache = new(() =>
            TableReaderV2.Parse<BackgroundTable>()
                .Where(background => background.Id > 0 && background.IsFree > 0)
                .Select(background => background.Id)
                .Distinct()
                .Order()
                .ToArray());
        private static readonly Lazy<int[]> SimulateTrainBossFirstNpcIdsCache = new(() =>
            TableReaderV2.Parse<SimulateTrainMonsterTable>()
                .Where(row => row.NpcId.Count > 0)
                .Select(row => row.NpcId[0])
                .Distinct()
                .ToArray());
        private static readonly Lazy<uint[]> SimulateTrainBossIdsCache = new(() =>
            TableReaderV2.Parse<SimulateTrainMonsterTable>()
                .Where(row => row.NpcId.Count > 0)
                .Select(row => (uint)row.Id)
                .Distinct()
                .Order()
                .ToArray());
        private static readonly Lazy<int[]> InitHeadPortraitIdsCache = new(() =>
            TableReaderV2.Parse<HeadPortraitTable>()
                .Where(head => head.IsInit == 1)
                .Select(head => head.Id)
                .ToArray());
        private static readonly Lazy<IReadOnlyDictionary<int, List<int>>> BaselineGatherRewardsByCharIdCache = new(() =>
        {
            Dictionary<int, List<int>> map = new();
            foreach (ExhibitionRewardTable reward in TableReaderV2.Parse<ExhibitionRewardTable>())
            {
                if (reward.LevelId == 1 && reward.ConditionIds.Count == 0)
                {
                    if (!map.TryGetValue(reward.CharacterId, out List<int>? list))
                        map[reward.CharacterId] = list = new List<int>(1);
                    list.Add(reward.Id);
                }
            }
            return map;
        });
        private static readonly Lazy<IReadOnlyDictionary<int, int>> ExhibitionRewardIdsWithRewardCache = new(() =>
            TableReaderV2.Parse<ExhibitionRewardTable>()
                .Where(reward => reward.RewardId is > 0)
                .ToDictionary(reward => reward.Id, reward => reward.RewardId!.Value));
        private static readonly Lazy<int[]> SignInType1TimeIdsCache = new(() =>
            TableReaderV2.Parse<SignInTable>()
                .Where(signIn => signIn.Type == 1 && signIn.TimeId is > 0)
                .Select(signIn => signIn.TimeId!.Value)
                .Distinct()
                .ToArray());
        private static readonly Lazy<int[]> WheelchairTimeIdsCache = new(() =>
        {
            var skipFunctions = TableReaderV2.GetOrBuildIndex<SkipFunctionalTable, int>("SkipId", static skip => skip.SkipId);
            List<int> ids = [];
            foreach (ActivityBtnTable button in TableReaderV2.Parse<ActivityBtnTable>()
                .Where(button => button.TimeId is > 0 && button.ManagerName?.Contains("Wheelchair", StringComparison.OrdinalIgnoreCase) == true)
                .OrderBy(button => button.Id))
            {
                if (button.TimeId is int timeId && skipFunctions.TryGetValue(button.SkipId, out SkipFunctionalTable? skip)
                    && skip.UiName?.Contains("Wheelchair", StringComparison.OrdinalIgnoreCase) == true)
                    ids.Add(timeId);
            }
            foreach (int timeId in TableReaderV2.Parse<AscNet.Table.V2.share.wheelchairmanual.WheelchairManualGuideActivityPeriodTable>()
                .Select(period => period.TimeId))
                ids.Add(timeId);
            return ids.Distinct().ToArray();
        });
        private sealed record TimeLimitControlCacheEntry(long Second, bool Wheelchair, List<TimeLimitCtrlConfigList> Controls);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> TimeLimitBoundStringCache = new();
        private static TimeLimitControlCacheEntry? CachedTimeLimitControls;

        private const long DefaultChatBoardId = 25000001;
        private const int ChangeAssistCharIdRejectedCode = 20002006;


        private static readonly long[] DefaultChatBoardIds =
        [
            25000001,
            25000002,
            25000003,
            25000004,
            25000008,
            25000010
        ];

        private static readonly long[] DefaultCommunicationIds =
        [
            101, 102, 103, 104, 1, 105, 2, 3, 111, 106, 4, 5, 107, 108, 6, 7, 8, 9, 109,
            10, 11, 112, 12, 110, 14, 19, 25, 18, 20, 22, 24, 555, 21, 23, 599, 600,
            3108, 4108, 557, 558, 601, 602, 603, 604, 605, 556, 606, 607, 608, 609
        ];


        [RequestPacketHandler("HandshakeRequest")]
        public static void HandshakeRequestHandler(Session session, Packet.Request packet)
        {
            HandshakeRequest request = packet.Deserialize<HandshakeRequest>();
            session.MarkHandshaken(request.DocumentVersion, request.ApplicationVersion);
            // TODO: make this somehow universal, look into better architecture to handle packets
            // and automatically log their deserialized form

            HandshakeResponse response = new()
            {
                Code = 0,
                UtcOpenTime = 0,
                Sha1Table = null
            };

            session.SendResponse(response, packet.Id);
        }

        [RequestPacketHandler("LoginRequest")]
        public static void LoginRequestHandler(Session session, Packet.Request packet)
        {
            LoginRequest request = packet.Deserialize<LoginRequest>();
            Player? player = Player.FromToken(request.Token);

            if (player is null)
            {
                session.SendResponse(new LoginResponse
                {
                    Code = 1007 // LoginInvalidLoginToken
                }, packet.Id);
                return;
            }

            object opLock = Session.GetPlayerOperationLock(player.PlayerData.Id);
            bool contended = !Monitor.TryEnter(opLock);
            if (contended)
                Monitor.Enter(opLock);
            try
            {
                if (contended)
                {
                    player = Player.FromToken(request.Token);
                    if (player is null)
                    {
                        session.SendResponse(new LoginResponse
                        {
                            Code = 1007 // LoginInvalidLoginToken
                        }, packet.Id);
                        return;
                    }
                }

                Session? previousSession = FindOtherPlayerSession(session, player.PlayerData.Id);
                if (previousSession is not null)
                {
                    // GateServerForceLogoutByAnotherLogin
                    previousSession.SendPush(new ForceLogoutNotify { Code = 1018 });
                    previousSession.DisconnectProtocol();

                    // The previous session persisted its latest state while disconnecting.
                    player = Player.FromToken(request.Token);
                    if (player is null)
                    {
                        session.SendResponse(new LoginResponse
                        {
                            Code = 1007 // LoginInvalidLoginToken
                        }, packet.Id);
                        return;
                    }
                }

                TryApplyClientRegion(player);

                PayModule.RememberCnFirstPayClientVersion(player,
                    session.ClientApplicationVersion, session.ClientDocumentVersion);
                player.SimulatedBattlefield ??= new();
                if (player.SimulatedBattlefield.BossRankPlatform != request.LoginPlatform)
                    player.SimulatedBattlefield.BossRankPlatform = request.LoginPlatform;

                session.IsAndroidClient = ClientRegions.IsAndroid(player.Token);
                player.ClientIsAndroid = session.IsAndroidClient;
                (Character character, Stage stage, Inventory inventory) = LoadPlayerCollections(player.PlayerData.Id, player.GatherRewards);
                player.NormalizeEquipReferences(character.Equips.Select(equip => equip.Id).ToHashSet());
                session.Authenticate(player, character, stage, inventory, guildIdentityReady: false);

                // BeginLogin performs a checked save, persisting the login header updates above as well.
                GuildModule.BeginLogin(session);

                session.SendResponse(new LoginResponse
                {
                    Code = 0,
                    ReconnectToken = player.Token,
                    UtcOffset = 0,
                    UtcServerTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                }, packet.Id);

                try
                {
                    DoLogin(session);
                }
                catch
                {
                    session.DisconnectProtocol(persistState: false);
                    throw;
                }
                P2P.P2PBridge.SyncLocalProfile(session);
                GuildModule.SyncSessionGuildToP2P(session);
                RepublishP2PScoresSafe(session);
            }
            finally
            {
                Monitor.Exit(opLock);
            }
        }

        private static (Character Character, Stage Stage, Inventory Inventory) LoadPlayerCollections(long uid, IReadOnlyCollection<int> gatherRewards)
        {
            Task<Character> characterTask = Task.Run(() => Character.FromUid(uid, gatherRewards));
            Task<Stage> stageTask = Task.Run(() => Stage.FromUid(uid));
            Task<Inventory> inventoryTask = Task.Run(() => Inventory.FromUid(uid));
            Task.WhenAll(characterTask, stageTask, inventoryTask).GetAwaiter().GetResult();
            return (characterTask.Result, stageTask.Result, inventoryTask.Result);
        }

        /// <summary>
        /// The gate request (SDK package) decided the client's region; it is persisted because a reconnect has no gate request.
        /// EN is stored as null so EN accounts are never rewritten.
        /// </summary>
        internal static void ApplyClientRegion(Player player)
        {
            if (TryApplyClientRegion(player))
                player.Save();
        }

        private static bool TryApplyClientRegion(Player player)
        {
            string? clientRegion = ClientRegions.Recall(player.Token) ?? player.ClientRegion;
            clientRegion = clientRegion == ClientRegions.Default ? null : clientRegion;
            if (player.ClientRegion == clientRegion)
                return false;
            player.ClientRegion = clientRegion;
            return true;
        }

        [RequestPacketHandler("ReconnectRequest")]
        public static void ReconnectRequestHandler(Session session, Packet.Request packet)
        {
            ReconnectRequest request = packet.Deserialize<ReconnectRequest>();
            // Mark any matching live session superseded in-memory BEFORE Player.FromToken queries MongoDB
            // so slow DB lookups on mobile cannot let an old socket finish and advance ClientPacketNos.
            Session? existingSession = FindOtherPlayerSession(session, request.PlayerId);
            if (existingSession?.player is { } existingPlayer && existingPlayer.Token == request.Token)
                existingSession.MarkSupersededByReconnect();

            Player? candidate = session.player ?? Player.FromToken(request.Token);
            if (candidate?.PlayerData.Id != request.PlayerId)
            {
                session.SendResponse(new ReconnectResponse
                {
                    Code = 1029 // ReconnectInvalidToken
                }, packet.Id);
                return;
            }

            FindOtherPlayerSession(session, candidate.PlayerData.Id)?.MarkSupersededByReconnect();

            object opLock = Session.GetPlayerOperationLock(candidate.PlayerData.Id);
            bool contended = !Monitor.TryEnter(opLock);
            if (contended)
                Monitor.Enter(opLock);
            try
            {
                Player? player = session.player;
                if (player is null)
                {
                    player = contended ? Player.FromToken(request.Token) : candidate;
                    if (player?.PlayerData.Id != request.PlayerId)
                    {
                        session.SendResponse(new ReconnectResponse
                        {
                            Code = 1029 // ReconnectInvalidToken
                        }, packet.Id);
                        return;
                    }
                }

                Session? previousSession = FindOtherPlayerSession(session, player.PlayerData.Id);
                if (previousSession is not null)
                {
                    previousSession.MarkSupersededByReconnect();
                    previousSession.SendPush(new ForceLogoutNotify { Code = 1018 });
                    previousSession.DisconnectProtocol();
                    player = Player.FromToken(request.Token);
                    if (player?.PlayerData.Id != request.PlayerId)
                    {
                        session.SendResponse(new ReconnectResponse
                        {
                            Code = 1029 // ReconnectInvalidToken
                        }, packet.Id);
                        return;
                    }
                }

                session.log.Debug("Player is reconnecting...");
                if (!session.IsAuthenticated || previousSession is not null)
                {
                    session.log.Debug("Reassigning player props...");
                    (Character character, Stage stage, Inventory inventory) = LoadPlayerCollections(player.PlayerData.Id, player.GatherRewards);
                    if (player.NormalizeEquipReferences(character.Equips.Select(equip => equip.Id).ToHashSet()))
                        player.Save();
                    if (!session.IsAuthenticated)
                        session.IsAndroidClient = ClientRegions.TryIsAndroid(player.Token, out bool android)
                            ? android : player.ClientIsAndroid ?? false;
                    session.Authenticate(player, character, stage, inventory);
                }
                else
                {
                    session.player = player;
                }
                session.ContinuePushSequenceFrom(request.LastMsgSeqNo);
                session.SendResponse(new ReconnectResponse
                {
                    ReconnectToken = request.Token,
                    RequestNo = Session.LastClientPacketNo(player.PlayerData.Id, request.LastMsgSeqNo)
                }, packet.Id);
                session.GuildIdentityReady = true;
                ArenaModule.ReconcileReconnect(session);
                BossModule.ReconcileReconnect(session);
                PartnerModule.SyncArchive(session);
                P2P.P2PBridge.SyncLocalProfile(session);
                GuildModule.SyncSessionGuildToP2P(session);
                RepublishP2PScoresSafe(session);
                TaskModule.SeedTaskSnapshot(session);
                session.MarkCleanReconnectState();
            }
            finally
            {
                Monitor.Exit(opLock);
            }
        }

        private static void RepublishP2PScoresSafe(Session session)
        {
            try
            {
                ArenaModule.PublishCurrentScoreIfEligible(session);
                BossModule.PublishCurrentScoresIfEligible(session);
            }
            catch (Exception ex)
            {
                session.log.Debug($"Best-effort P2P leaderboard republish skipped: {ex.Message}");
            }
        }

        private static Session? FindOtherPlayerSession(Session session, long playerId)
        {
            return Server.Instance.Sessions.Values.FirstOrDefault(candidate =>
                !ReferenceEquals(candidate, session)
                && candidate.player is not null
                && candidate.player.PlayerData.Id == playerId);
        }

        [RequestPacketHandler("ClientVersionRequest")]
        public static void ClientVersionRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<ClientVersionRequest>();
            session.SendResponse(new ClientVersionResponse { Version = DocumentVersionFor(session) }, packet.Id);
        }

        [RequestPacketHandler("SetServerBeanRequest")]
        public static void SetServerBeanRequestHandler(Session session, Packet.Request packet)
        {
            _ = packet.Deserialize<SetServerBeanRequest>();
            session.SendResponse(new SetServerBeanResponse(), packet.Id);
        }

        [RequestPacketHandler("SyncReadGameNoticeRequest")]
        public static void SyncReadGameNoticeRequestHandler(Session session, Packet.Request packet)
        {
            SyncReadGameNoticeRequest request = packet.Deserialize<SyncReadGameNoticeRequest>();
            SyncGameNoticeInfos(session.player, request.GameNoticeInfos);
            session.SendResponse(new SyncReadGameNoticeResponse(), packet.Id);
        }

        [RequestPacketHandler("ChangeAssistCharIdRequest")]
        public static void ChangeAssistCharIdRequestHandler(Session session, Packet.Request packet)
        {
            ChangeAssistCharIdRequest request = packet.Deserialize<ChangeAssistCharIdRequest>();
            int currentAssistCharacterId = ResolveAssistCharacterId(session);

            ChangeAssistCharIdResponse response = new();
            if (request.AssistCharId == currentAssistCharacterId
                || !session.character.Characters.Any(character => (int)character.Id == request.AssistCharId))
            {
                response.Code = ChangeAssistCharIdRejectedCode;
                session.SendResponse(response, packet.Id);
                return;
            }

            session.player.AssistCharacterId = request.AssistCharId;
            session.player.Save();
            session.SendResponse(response, packet.Id);
        }

        [RequestPacketHandler("UnlockArchiveComicsRequest")]
        public static void UnlockArchiveComicsRequestHandler(Session session, Packet.Request packet)
        {
            UnlockArchiveComicsRequest request = packet.Deserialize<UnlockArchiveComicsRequest>();
            List<int> successIds = UnlockArchiveComics(session.player, request.Ids);
            session.SendResponse(new UnlockArchiveComicsResponse
            {
                Code = 0,
                SuccessIds = successIds
            }, packet.Id);
        }

        private static List<int> UnlockArchiveComics(Player player, List<int>? requestedIds)
        {
            List<int> successIds = new();
            if (requestedIds is null || requestedIds.Count == 0)
                return successIds;

            player.UnlockComics ??= new();
            foreach (int requestedId in requestedIds)
            {
                if (requestedId <= 0 || player.UnlockComics.Contains(requestedId) || successIds.Contains(requestedId))
                    continue;

                player.UnlockComics.Add(requestedId);
                successIds.Add(requestedId);
            }

            if (successIds.Count == 0)
                return successIds;

            player.UnlockComics.Sort();
            player.Save();
            return successIds;
        }

        private static void SyncGameNoticeInfos(Player player, List<RedPointGameNoticeInfo>? gameNoticeInfos)
        {
            if (gameNoticeInfos is null || gameNoticeInfos.Count == 0)
                return;

            player.RedPointRecords ??= new();
            Dictionary<string, RedPointGameNoticeInfo> savedById = player.RedPointRecords.GameNoticeInfos
                .Where(IsValidGameNoticeInfo)
                .GroupBy(info => info.NoticeId)
                .ToDictionary(group => group.Key, group => group.OrderByDescending(info => info.ModifyTime).First());

            bool changed = false;
            foreach (RedPointGameNoticeInfo noticeInfo in gameNoticeInfos.Where(IsValidGameNoticeInfo))
            {
                if (savedById.TryGetValue(noticeInfo.NoticeId, out RedPointGameNoticeInfo? saved)
                    && saved.ModifyTime == noticeInfo.ModifyTime
                    && saved.EndTime == noticeInfo.EndTime)
                {
                    continue;
                }

                savedById[noticeInfo.NoticeId] = noticeInfo;
                changed = true;
            }

            if (!changed && savedById.Count == player.RedPointRecords.GameNoticeInfos.Count)
                return;

            player.RedPointRecords.GameNoticeInfos = savedById.Values
                .OrderBy(info => info.NoticeId, StringComparer.Ordinal)
                .ToList();
            player.Save();
        }

        private static bool IsValidGameNoticeInfo(RedPointGameNoticeInfo noticeInfo)
        {
            return !string.IsNullOrWhiteSpace(noticeInfo.NoticeId);
        }

        [RequestPacketHandler("ReconnectAck")]
        public static void ReconnectAckHandler(Session session, Packet.Request packet)
        {
            // Retail clients send ReconnectAck as a client push; the push path logs it.
        }

        [RequestPacketHandler("FinishBriefStoryRequest")]
        public static void FinishBriefStoryRequestHandler(Session session, Packet.Request packet)
        {
            FinishBriefStoryRequest request = packet.Deserialize<FinishBriefStoryRequest>();
            FinishBriefStoryResponse response = new()
            {
                Code = 0
            };

            if (IsValidBriefStoryId(request.Id))
                session.player.AddFinishedBriefStoryId(request.Id);

            session.SendResponse(response, packet.Id);
        }

        private static bool IsValidBriefStoryId(int storyId)
        {
            return storyId > 0
                && TableReaderV2.Parse<AscNet.Table.V2.share.activitybrief.ActivityBriefStoryTable>()
                    .Any(story => story.Id == storyId);
        }

        internal static NotifyBriefStoryData BuildNotifyBriefStoryData(Player player)
        {
            return new()
            {
                FinishedIds = player.BriefStoryFinishedIds.Distinct().OrderBy(id => id).Cast<dynamic>().ToList()
            };
        }
        
        internal static void SendLoginState(Session session)
        {
            SendNotifyLogin(session, BuildNotifyLogin(session));
        }

        private static TimeLimitCtrlConfigList MakeTimeLimitControl(long id, long startTime, long endTime)
        {
            return new()
            {
                Id = id,
                StartTime = startTime,
                EndTime = endTime,
                StartTimeStr = FormatTimeLimitBound(startTime),
                EndTimeStr = FormatTimeLimitBound(endTime)
            };
        }

        /// <summary>Deterministic UTC display string ("yyyy/M/d H:mm"); null when the bound is unbounded (0).</summary>
        private static string? FormatTimeLimitBound(long unixSeconds)
        {
            if (unixSeconds == 0)
                return null;
            return TimeLimitBoundStringCache.GetOrAdd(unixSeconds, static ts =>
                DateTimeOffset.FromUnixTimeSeconds(ts).ToUniversalTime().ToString("yyyy/M/d H:mm"));
        }

        private static List<TimeLimitCtrlConfigList> BuildTimeLimitControlConfigList()
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            bool wheelchair = WheelchairManualModule.IsActive(now);
            if (ActivityScheduleService.TestEntries.Count > 0)
                return BuildTimeLimitControlConfigList(now, wheelchair);

            long sec = now.ToUnixTimeSeconds();
            TimeLimitControlCacheEntry? cached = Volatile.Read(ref CachedTimeLimitControls);
            if (cached is not null && cached.Second == sec && cached.Wheelchair == wheelchair)
                return cached.Controls;

            List<TimeLimitCtrlConfigList> built = BuildTimeLimitControlConfigList(now, wheelchair);
            Volatile.Write(ref CachedTimeLimitControls, new TimeLimitControlCacheEntry(sec, wheelchair, built));
            return built;
        }

        internal static List<TimeLimitCtrlConfigList> BuildTimeLimitControlConfigList(
            DateTimeOffset now,
            bool wheelchairActivityActive)
        {
            IReadOnlyList<ActivityScheduleEntry> allSchedules = ActivityScheduleService.All;
            Dictionary<long, TimeLimitCtrlConfigList> controls = new(allSchedules.Count + 64);
            for (int i = 0; i < allSchedules.Count; i++)
            {
                ActivityScheduleEntry row = allSchedules[i];
                controls[row.Id] = MakeTimeLimitControl(row.Id, row.StartTime, row.EndTime);
            }
            foreach (var anchor in TransfiniteModule.GetAnchoredActivities())
            {
                controls[anchor.Schedule.Id] = MakeTimeLimitControl(
                    anchor.Schedule.Id,
                    anchor.Schedule.StartTime,
                    anchor.EndTime == long.MaxValue ? 0 : anchor.EndTime);
            }

            void AddDerived(long id, long startTime, long endTime)
            {
                if (id > 0)
                    controls.TryAdd(id, MakeTimeLimitControl(id, startTime, endTime));
            }

            List<PassportActivityTable> passports = TableReaderV2.Parse<PassportActivityTable>();
            for (int i = 0; i < passports.Count; i++)
            {
                PassportActivityTable passport = passports[i];
                if (passport.TimeId is > 0
                    && ActivityScheduleService.TryGet(passport.TimeId.Value, out ActivityScheduleEntry schedule)
                    && schedule.IsOpen(now))
                {
                    foreach ((long timeId, long start, long end) in ActivityScheduleService.PassportRoundWindows(passport))
                        AddDerived(timeId, start, end);
                }
            }

            IReadOnlyDictionary<int, ActivityBriefGroupTable> groups =
                TableReaderV2.GetOrBuildIndex<ActivityBriefGroupTable, int>("Id", static group => group.Id);
            List<ActivityBriefTable> briefs = TableReaderV2.Parse<ActivityBriefTable>();
            for (int i = 0; i < briefs.Count; i++)
            {
                ActivityBriefTable brief = briefs[i];
                if (brief.TimeId <= 0)
                    continue;
                bool anyOpen = false;
                long minStart = long.MaxValue;
                long maxEnd = 0;
                bool anyUnboundedEnd = false;
                List<int> gids = brief.GroupIdList;
                for (int j = 0; j < gids.Count; j++)
                {
                    int groupId = gids[j];
                    if (groupId > 0 && groups.TryGetValue(groupId, out ActivityBriefGroupTable? grp)
                        && grp.TimeId is int tid and > 0
                        && ActivityScheduleService.TryGet(tid, out ActivityScheduleEntry schedule)
                        && schedule.IsOpen(now))
                    {
                        anyOpen = true;
                        if (schedule.StartTime < minStart) minStart = schedule.StartTime;
                        if (schedule.EndTime == 0) anyUnboundedEnd = true;
                        else if (schedule.EndTime > maxEnd) maxEnd = schedule.EndTime;
                    }
                }
                if (anyOpen)
                    AddDerived(brief.TimeId, minStart, anyUnboundedEnd ? 0 : maxEnd);
            }

            IReadOnlyDictionary<int, TeachingActivityTable> teachingActivities =
                TableReaderV2.GetOrBuildIndex<TeachingActivityTable, int>("Id", static activity => activity.Id);
            IReadOnlyDictionary<int, SkipFunctionalTable> skipFunctions =
                TableReaderV2.GetOrBuildIndex<SkipFunctionalTable, int>("SkipId", static skip => skip.SkipId);
            List<NewActivityCalendarActivityTable> calendars = TableReaderV2.Parse<NewActivityCalendarActivityTable>();
            List<NewActivityCalendarActivityTable>? openCalendars = null;
            for (int i = 0; i < calendars.Count; i++)
            {
                NewActivityCalendarActivityTable cal = calendars[i];
                if (ActivityScheduleService.TryGet(cal.MainTimeId, out ActivityScheduleEntry schedule) && schedule.IsOpen(now))
                    (openCalendars ??= []).Add(cal);
            }
            if (openCalendars is not null)
            {
                if (openCalendars.Count > 1)
                    openCalendars.Sort(static (a, b) => a.ActivityId.CompareTo(b.ActivityId));
                for (int i = 0; i < openCalendars.Count; i++)
                {
                    NewActivityCalendarActivityTable calendar = openCalendars[i];
                    ActivityScheduleService.TryGet(calendar.MainTimeId, out ActivityScheduleEntry outerSchedule);
                    if (!skipFunctions.TryGetValue(calendar.SkipId, out SkipFunctionalTable? skip))
                        continue;

                    List<int> cparams = skip.CustomParams;
                    int pId = skip.ParamId ?? 0;
                    if (cparams.Count == 0)
                    {
                        if (pId > 0 && teachingActivities.TryGetValue(pId, out TeachingActivityTable? teaching) && teaching.TimeId is > 0)
                            AddDerived(teaching.TimeId.Value, outerSchedule.StartTime, outerSchedule.EndTime);
                    }
                    else
                    {
                        foreach (int teachingActivityId in cparams.Append(pId).Where(id => id > 0).Distinct().OrderBy(id => id))
                        {
                            if (teachingActivities.TryGetValue(teachingActivityId, out TeachingActivityTable? teaching) && teaching.TimeId is > 0)
                                AddDerived(teaching.TimeId.Value, outerSchedule.StartTime, outerSchedule.EndTime);
                        }
                    }
                }
            }

            int[] signInTimeIds = SignInType1TimeIdsCache.Value;
            for (int i = 0; i < signInTimeIds.Length; i++)
                AddDerived(signInTimeIds[i], 0, 0);

            if (wheelchairActivityActive)
            {
                int[] wcTimeIds = WheelchairTimeIdsCache.Value;
                for (int i = 0; i < wcTimeIds.Length; i++)
                    AddDerived(wcTimeIds[i], 0, 0);
            }

            foreach (TimeLimitCtrlConfigList control in GuildWarModule.BuildTimeLimits(now))
                controls[control.Id] = control;
            foreach (TimeLimitCtrlConfigList control in GuildBossModule.BuildTimeLimits(now))
                controls[control.Id] = control;
            foreach (TimeLimitCtrlConfigList control in DlcRelinkModule.BuildTimeLimits(now))
                AddDerived(control.Id, control.StartTime, control.EndTime);
            foreach (TimeLimitCtrlConfigList control in RaceModule.BuildTimeLimits(now))
                AddDerived(control.Id, control.StartTime, control.EndTime);

            List<TimeLimitCtrlConfigList> result = new(controls.Count);
            foreach (TimeLimitCtrlConfigList control in controls.Values)
            {
                (long start, long end) = ActivityScheduleService.ClientWindow(control.StartTime, control.EndTime, now);
                result.Add(start == control.StartTime && end == control.EndTime ? control : MakeTimeLimitControl(control.Id, start, end));
            }
            result.Sort(static (a, b) => a.Id.CompareTo(b.Id));
            return result;
        }

        private static List<FunctionOpenTimeConfig> BuildFunctionOpenTimeConfigList(
            IReadOnlyList<TimeLimitCtrlConfigList> controls)
        {
            HashSet<long> emittedTimeIds = new(controls.Count);
            for (int i = 0; i < controls.Count; i++)
                emittedTimeIds.Add(controls[i].Id);

            int[] bigWorldFunctionIds = BigWorldFunctionIdsCache.Value;
            int[] allBigWorldTimeIds = BigWorldCourseTimeIdsCache.Value;
            List<int> activeTimeIds = new(allBigWorldTimeIds.Length);
            for (int i = 0; i < allBigWorldTimeIds.Length; i++)
                if (emittedTimeIds.Contains(allBigWorldTimeIds[i]))
                    activeTimeIds.Add(allBigWorldTimeIds[i]);

            List<FunctionOpenTimeConfig> result = new(bigWorldFunctionIds.Length * activeTimeIds.Count);
            for (int i = 0; i < bigWorldFunctionIds.Length; i++)
            {
                int functionId = bigWorldFunctionIds[i];
                for (int j = 0; j < activeTimeIds.Count; j++)
                    result.Add(new FunctionOpenTimeConfig { FunctionId = functionId, TimeId = activeTimeIds[j] });
            }
            return result;
        }

        private static List<dynamic> BuildPurchaseClientInfoLoginData(Player player)
        {
            List<PurchasePackageYKUiConfigTable> packages =
                TableReaderV2.Parse<PurchasePackageYKUiConfigTable>(player.ClientRegion);
            int monthlyUiType = MonthlyPurchaseUiTypeCache.Value;
            long purchaseDay = PayModule.PurchaseDay();
            List<PurchasePackageYKUiConfigTable> sorted = new(packages);
            sorted.Sort(static (a, b) => a.Id.CompareTo(b.Id));
            List<dynamic> result = new(sorted.Count);
            for (int i = 0; i < sorted.Count; i++)
            {
                uint pkgId = (uint)sorted[i].Id;
                int remainDays = PayModule.RemainingDays(player, pkgId);
                result.Add(new GetPurchaseListResponse.GetPurchaseListResponsePurchaseInfo
                {
                    Id = pkgId,
                    UiType = monthlyUiType,
                    BuyTimes = Math.Max(player.PurchaseBuyTimes.GetValueOrDefault(pkgId), remainDays > 0 ? 1 : 0),
                    DailyRewardRemainDay = remainDays,
                    BuyLimitRemainDay = remainDays,
                    IsDailyRewardGet = player.PurchaseDailyPasses.GetValueOrDefault(pkgId)?.LastClaimDay == purchaseDay
                });
            }
            return result;
        }

        private static void SendNotifyLogin(Session session, NotifyLogin payload)
        {
            if (session.IsAndroidClient)
                session.SendPush("NotifyLogin", AndroidNotifyLoginSerializer.Serialize(payload, isAndroid: true));
            else
                session.SendPush(payload);
        }

        private static NotifyLogin BuildNotifyLogin(Session session) =>
            BuildNotifyLogin(session, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        private static NotifyLogin BuildNotifyLogin(Session session, long now)
        {
            ItemModule.ResumePendingItemUse(session);
            ItemModule.ResumePendingBuyAsset(session);
            ItemModule.ReconcileDailyAssetPurchaseCounts(session.inventory);
            PayModule.ResumePendingPurchase(session, out _);
            DrawModule.ResumePendingDraw(session);
            GachaManager.RecoverPending(session);
            MineSweepingModule.RecoverPending(session);
            StudyProgressModule.ResumePartialTreasureClaims(session);
            PartnerModule.ResumePendingPartnerDecompose(session);
            BiancaTheatreModule.PrepareLogin(session);
            GuildModule.PrepareLogin(session);
            GuildBossModule.PrepareLogin(session);
            GuildWarModule.PrepareLogin(session);
            GuildDormModule.PrepareLogin(session);
            WheelchairManualModule.RefreshProgress(session);
            BossModule.PrepareLoginAt(session, now);
            BossInshotModule.PrepareLogin(session.player, DateTimeOffset.UtcNow);
            FashionStoryModule.PrepareLogin(session.player, DateTimeOffset.UtcNow);
            TransfiniteModule.PrepareLogin(session, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (Common.Common.config.SkipCommonGuides)
                GuideModule.SkipCommonGuides(session.player);
            GuideModule.ReconcileStageCompletedGuides(session.player, session.stage);
            if (session.inventory.ReconcileBatchItems(now))
                session.inventory.Save();
            MainUiSkinModule.BackfillFromOwnedBackgrounds(session.player);
            string? clientRegion = session.player.ClientRegion;
            List<Item> loginItems = Inventory.FilterClientItems(session.inventory.Items, clientRegion);
            List<TimeLimitCtrlConfigList> timeLimitControls = BuildTimeLimitControlConfigList();
            NotifyLogin notifyLogin = new()
            {
                PlayerData = session.player.PlayerData,
                TimeLimitCtrlConfigList = timeLimitControls,
                ItemList = loginItems,
                ItemRecycleDict = session.inventory.BuildItemRecycleDict(loginItems, now, region: clientRegion),
                CharacterList = session.character.Characters.Select(ToLoginCharacter).ToList(),
                EquipList = session.character.Equips,
                // The client computes construct power from these garrisons before any Border Pact request.
                AssignChapterRecord = AssignModule.BuildLoginChapterRecords(session),
                FashionList = session.character.Fashions,
                WeaponFashionList = session.character.WeaponFashions
                    .Select(fashion => new WeaponFashionData
                    {
                        Id = fashion.Id,
                        ExpireTime = fashion.ExpireTime,
                        UseCharacterList = fashion.UseCharacterList.ToList()
                    })
                    .ToList(),
                PartnerList = session.character.Partners,
                FashionSuitList = FashionModule.BuildClaimedFashionSuits(session),
                FashionColors = BuildOwnedFashionColors(session.character),
                HeadPortraitList = session.player.HeadPortraits,
                TeamGroupData = session.player.TeamGroups,
                TeamPrefabData = (session.player.TeamPrefabs ?? [])
                    .OfType<TeamPrefabData>()
                    .Select((teamPrefab, index) => new { Key = index + 1, Value = teamPrefab })
                    .ToDictionary(entry => entry.Key, entry => entry.Value),
                FubenData = new()
                {
                    StageData = BuildLoginStageData(session),
                    FubenBaseData = new(),
                    UnlockHideStages = FightModule.BuildUnlockedHideStages(session.stage)
                },
                IsSetFightCgEnable = true,
                FubenMainLineData = session.player.FubenMainLineData,
                FubenEventData = new(),
                FubenMainLine2Data = MainLine2Module.BuildLoginData(session),
                FubenMainLineLuosaitaData = MainLineLuosaitaPayloadFactory.BuildLoginData(session.stage),
                FubenChapterExtraLoginData = new() { TreasureData = session.player.ExtraChapterTreasures.Select(id => (object)id).ToList() },
                FubenUrgentEventData = new(),
                AutoFightRecords = MiscPlayerModule.BuildLoginRecords(session.player).Cast<dynamic>().ToList(),
                FubenShortStoryLoginData = new() { TreasureData = session.player.ShortStoryTreasures.Select(id => (object)id).ToList() },
                SignInfos = SignInModule.BuildLoginSignInfos(session.player),
                UseBackgroundId = session.player.UseBackgroundId,
                HaveBackgroundIds = BuildHaveBackgroundIds(session.player),
                RandomBackgroundLoginData = WardrobePhotoModule.BuildRandomBackgroundLoginData(session.player),
                PurchaseClientInfoLoginData = BuildPurchaseClientInfoLoginData(session.player),
                FunctionOpenTimeConfigList = BuildFunctionOpenTimeConfigList(timeLimitControls),
                DlcPlayerData = new(),
                DlcCharacterList = session.character.Characters.Select(ToDlcCharacter).ToList(),
                RedPointRecords = session.player.RedPointRecords ?? new(),
                AudioPlayerLoginData = AudioPlayerModule.BuildLoginData(session.player),
                KeyPadSetting = session.player.KeyPadSetting,
                HaveMainUiSkinIds = MainUiSkinModule.BuildHaveMainUiSkinIds(session.player),
                UseMainUiSkinId = MainUiSkinModule.ResolveUseMainUiSkinId(session.player),
                EvolutionHeadPortraitData = EvolutionHeadPortraitModule.BuildLoginData(session.player),
                UrlContigDictionary = new(),
                FashionActionCounts = new(),
                BigWorldStageDataList = BigWorld.BigWorldMainlineModule.BuildLoginStageDataList(session.player),
                BigWorldMainlineMainDataList = BigWorld.BigWorldMainlineModule.BuildLoginMainDataList(session.player),
                BigWorldMainlineMessageState = BigWorld.BigWorldMainlineModule.BuildLoginMessageState(session.player)
            };
            if (notifyLogin.PlayerData.DisplayCharIdList.Count < 1)
                notifyLogin.PlayerData.DisplayCharIdList.Add(notifyLogin.PlayerData.DisplayCharId);


            notifyLogin.PlayerData.ShieldFuncList ??= new List<dynamic>();
            notifyLogin.PlayerData.ShieldFuncList.RemoveAll(IsHomeChatShieldFunction);
            if (notifyLogin.PlayerData.ShieldFuncList.Count == 0)
                notifyLogin.PlayerData.ShieldFuncList.Add(8001);

            notifyLogin.PlayerData.Communications ??= new List<long>();
            HashSet<long> communicationIds = notifyLogin.PlayerData.Communications.ToHashSet();
            foreach (long communicationId in DefaultCommunicationIds)
            {
                if (communicationIds.Add(communicationId))
                    notifyLogin.PlayerData.Communications.Add(communicationId);
            }


            return notifyLogin;
        }

        private static Dictionary<int, List<int>> BuildOwnedFashionColors(Character character)
        {
            character.FashionColors ??= [];
            return TableReaderV2.Parse<FashionColorTable>()
                .Where(color =>
                    color.Id > 0
                    && character.FashionColors.TryGetValue(
                        color.OriginalFashionId,
                        out List<int>? ownedColors)
                    && ownedColors.Contains(color.Id))
                .GroupBy(color => color.OriginalFashionId)
                .ToDictionary(
                    group => group.Key,
                    group => group.Select(color => color.Id).Distinct().Order().ToList());
        }

        private static bool IsHomeChatShieldFunction(dynamic value)
        {
            try
            {
                long functionId = Convert.ToInt64(value);
                return functionId is 802 or 803;
            }
            catch
            {
                return false;
            }
        }

        internal static List<int> BuildHaveBackgroundIds(Player player)
        {
            int[] freeIds = FreeBackgroundIdsCache.Value;
            if ((player.OwnedBackgroundIds is null || player.OwnedBackgroundIds.Count == 0)
                && (player.UseBackgroundId <= 0 || Array.BinarySearch(freeIds, player.UseBackgroundId) >= 0))
            {
                return [.. freeIds];
            }

            HashSet<int> backgroundIds = new(freeIds);
            if (player.OwnedBackgroundIds is not null)
                backgroundIds.UnionWith(player.OwnedBackgroundIds);
            if (player.UseBackgroundId > 0)
                backgroundIds.Add(player.UseBackgroundId);

            List<int> sorted = new(backgroundIds);
            sorted.Sort();
            return sorted;
        }

        private static Dictionary<long, StageDatum> BuildLoginStageData(Session session)
        {
            return session.stage?.Stages is null
                ? new Dictionary<long, StageDatum>()
                : new Dictionary<long, StageDatum>(session.stage.Stages);
        }




        private static DlcCharacter ToDlcCharacter(CharacterData character)
        {
            return new()
            {
                Id = character.Id,
                FashionId = character.FashionId,
                FashionColorId = 0,
                ChipFormId = 0,
                CreateTime = character.CreateTime,
                StyleType = 0
            };
        }

        private static NotifyMedalData BuildMedalLoginData(Player player)
        {
            return new NotifyMedalData
            {
                MedalInfos = (player.UnlockedMedals ?? [])
                    .Select(medal => new NotifyMedalData.NotifyMedalDataMedalInfo
                    {
                        Id = medal.Id,
                        Time = medal.Time,
                        KeepTime = medal.KeepTime
                    })
                    .ToList()
            };
        }

        private static NotifyChatBoardLoginData BuildChatBoardLoginData(Player player)
        {
            long now = DateTimeOffset.Now.ToUnixTimeSeconds();
            long defaultGetTime = player.PlayerData.CreateTime > 0 ? player.PlayerData.CreateTime : now;
            Dictionary<long, NotifyChatBoardLoginData.NotifyChatBoardLoginDataChatBoard> chatBoards =
                DefaultChatBoardIds.ToDictionary(
                    id => id,
                    id => new NotifyChatBoardLoginData.NotifyChatBoardLoginDataChatBoard
                    {
                        Id = id,
                        GetTime = defaultGetTime,
                        EndTime = 0
                    });
            foreach (ChatBoardUnlockState unlock in player.UnlockedChatBoards ?? [])
            {
                if (unlock.EndTime == 0 || unlock.EndTime > now)
                {
                    chatBoards[unlock.Id] = new NotifyChatBoardLoginData.NotifyChatBoardLoginDataChatBoard
                    {
                        Id = unlock.Id,
                        GetTime = unlock.GetTime,
                        EndTime = unlock.EndTime
                    };
                }
            }

            long currentChatBoardId = player.PlayerData.CurrentChatBoardId;
            if (currentChatBoardId > 0
                && !chatBoards.ContainsKey(currentChatBoardId)
                && !(player.UnlockedChatBoards ?? []).Any(unlock => unlock.Id == currentChatBoardId))
            {
                chatBoards[currentChatBoardId] = new NotifyChatBoardLoginData.NotifyChatBoardLoginDataChatBoard
                {
                    Id = currentChatBoardId,
                    GetTime = defaultGetTime,
                    EndTime = 0
                };
            }
            if (!chatBoards.ContainsKey(currentChatBoardId))
            {
                currentChatBoardId = DefaultChatBoardId;
                player.PlayerData.CurrentChatBoardId = currentChatBoardId;
            }

            return new()
            {
                CurrentChatBoardId = currentChatBoardId,
                ChatBoards = chatBoards.Values.OrderBy(chatBoard => chatBoard.Id).ToList()
            };
        }

        private static NotifyFunctionalEntranceData BuildFunctionalEntranceData(Player player)
        {
            return new() { RedPointDatas = new(player.FunctionalEntranceRedPoints) };
        }

        private static readonly Lazy<PurchaseCatalog> DailyPurchaseCatalog = new(() =>
            PurchaseCatalog.Load(JsonSnapshot.ResolvePath("Configs/client_purchases.json")));

        private static int CurrentPurchaseBuyTimes(Player player, Dictionary<dynamic, dynamic> info, long now)
        {
            uint id = Convert.ToUInt32(info["Id"]);
            int bought = player.PurchaseBuyTimes.GetValueOrDefault(id);
            long last = player.PurchaseLastBuyTimes.GetValueOrDefault(id);
            if (bought == 0 || last == 0
                || !info.TryGetValue("ClientResetInfo", out dynamic? raw)
                || raw is not Dictionary<dynamic, dynamic> reset)
                return bought;

            int resetOffset = DailyResetOffsetSeconds.Value;
            DateTime date = DateTimeOffset.FromUnixTimeSeconds(last - resetOffset).UtcDateTime;
            DateTime today = DateTimeOffset.FromUnixTimeSeconds(now - resetOffset).UtcDateTime;
            int resetType = reset.TryGetValue("ResetType", out dynamic? rt) && rt is not null ? Convert.ToInt32(rt) : -1;
            int dayCount = reset.TryGetValue("DayCount", out dynamic? dc) && dc is not null ? Convert.ToInt32(dc) : 0;
            bool elapsed = resetType switch
            {
                0 => date.Date < today.Date,
                1 => date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7))
                    < today.Date.AddDays(-(((int)today.DayOfWeek + 6) % 7)),
                2 => date.Year < today.Year || (date.Year == today.Year && date.Month < today.Month),
                3 => dayCount > 0 && ((now - resetOffset) / 86400) - ((last - resetOffset) / 86400) >= dayCount,
                _ => false
            };
            return elapsed ? 0 : player.PurchasePeriodBuyTimes.GetValueOrDefault(id, bought);
        }

        private static PurchaseDailyNotify BuildPurchaseDailyNotify(Player player, long now)
        {
            PurchaseDailyNotify notify = new();
            string? region = FreeNotice.RegionOf(player);
            foreach (dynamic entry in DailyPurchaseCatalog.Value.List([6], now, region))
            {
                if (entry is not Dictionary<dynamic, dynamic> info)
                    continue;
                int consumeCount = info.TryGetValue("ConsumeCount", out dynamic? cc) && cc is not null
                    ? Convert.ToInt32(cc)
                    : 0;
                if (consumeCount != 0
                    || !info.TryGetValue("ClientResetInfo", out dynamic? resetRaw)
                    || resetRaw is not Dictionary<dynamic, dynamic>
                    || PurchaseCatalog.AvailabilityCode(info, now) != 0)
                    continue;

                int buyLimit = info.TryGetValue("BuyLimitTimes", out dynamic? bl) && bl is not null
                    ? Convert.ToInt32(bl)
                    : 0;
                if (buyLimit > 0 && CurrentPurchaseBuyTimes(player, info, now) >= buyLimit)
                    continue;

                uint id = Convert.ToUInt32(info["Id"]);
                string fallbackName = info.TryGetValue("Name", out dynamic? nameRaw) && nameRaw is not null
                    ? Convert.ToString(nameRaw) ?? string.Empty
                    : string.Empty;
                int uiType = info.TryGetValue("UiType", out dynamic? uiRaw) && uiRaw is not null
                    ? Convert.ToInt32(uiRaw)
                    : 6;
                notify.FreeRewardInfoList.Add(new()
                {
                    Id = id,
                    Name = PurchaseCatalog.LocalName(id, region, fallbackName),
                    UiType = uiType
                });
            }

            return notify;
        }

        private static NotifyPurchaseRecommendConfig BuildPurchaseRecommendConfig()
        {
            return new()
            {
                Data = new()
                {
                    AddOrModifyConfigs = new(),
                    RemoveIds = []
                }
            };
        }

        private static NotifyRegression2Data BuildRegressionLoginData()
        {
            return new()
            {
                Data = new()
                {
                    ActivityData = new()
                    {
                        Id = 1,
                        State = 1
                    },
                    SignInData = null!
                }
            };
        }

        private static NotifyTask BuildEmptyNotifyTask()
        {
            return new()
            {
                Tasks = new()
            };
        }

        private static NotifyBfrtData BuildBfrtLoginData(Player player) => BfrtModule.BuildLoginData(player);

        /// <summary>
        /// True when the player's last recorded activity fell on an earlier 05:00-UTC business day
        /// than the current login, i.e. a business-day rollover occurred since the prior login.
        /// </summary>
        private static bool IsNewBusinessDay(long previousLastLoginTime, long currentTime)
        {
            if (previousLastLoginTime <= 0)
                return false;
            const long fiveAmUtcOffset = 5 * 3600;
            long previousBusinessDay = (previousLastLoginTime - fiveAmUtcOffset) / 86_400;
            long currentBusinessDay = (currentTime - fiveAmUtcOffset) / 86_400;
            return currentBusinessDay > previousBusinessDay;
        }

        private static uint NextDailyRefreshTime() =>
            DormModule.NextDailyRefreshTime(checked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

        private static readonly IReadOnlyDictionary<string, byte[]> SupportedStartupPushPayloads = new Dictionary<string, byte[]>
        {
            ["NotifyDlcFightCharacterId"] = SerializeStartupPayload(new Dictionary<string, object?>
            {
                ["FightCharacterId"] = 0
            }),
            ["NotifyDlcChipFormDataList"] = SerializeStartupPayload(new Dictionary<string, object?>
            {
                ["ChipFormDataList"] = Array.Empty<object>()
            }),
            ["NotifyDlcChipAssistChipId"] = SerializeStartupPayload(new Dictionary<string, object?>
            {
                ["AssistChipId"] = 0
            }),
            ["NotifyHoldRegressionIgnoreChannel"] = SerializeStartupPayload(new Dictionary<string, object?>
            {
                ["IgnoreChannelIds"] = Array.Empty<object>()
            }),
            ["NotifyNewActivityCalendarData"] = SerializeStartupPayload(BuildNewActivityCalendarPayload()),
            ["NotifyReviewConfig"] = SerializeStartupPayload(new Dictionary<string, object?>
            {
                ["ReviewActivityConfigList"] = Array.Empty<object>()
            }),
            ["NotifyGame2048DataDb"] = SerializeStartupPayload(BuildGame2048Payload()),
            ["NotifyGoldenMinerGameInfo"] = SerializeStartupPayload(BuildGoldenMinerPayload()),
            ["NotifyTaikoMasterData"] = SerializeStartupPayload(BuildTaikoMasterPayload()),
            ["NotifyTurntableData"] = SerializeStartupPayload(BuildTurntablePayload())
        };

        private static byte[] SerializeStartupPayload(Dictionary<string, object?> payload)
        {
            return MessagePackPayloads.Serialize(payload);
        }

        private static void SendEmptyStartupPush(Session session, string name)
        {
            if (name == "NotifyNewActivityCalendarData")
            {
                session.SendPush(name, SerializeStartupPayload(BuildNewActivityCalendarPayload(session)));
                return;
            }
            if (name == "NotifyAccumulateExpendData")
            {
                session.SendPush(name, SerializeStartupPayload(BuildAccumulateExpendPayload(DateTimeOffset.UtcNow)));
                return;
            }
            if (name == "NotifyItemRestrictLoginData")
            {
                session.SendPush(name, SerializeStartupPayload(BuildItemRestrictLoginData(session)));
                return;
            }
            if (name == nameof(NotifyWheelchairManualActivity))
            {
                session.SendPush(WheelchairManualModule.BuildPayload(session, DateTimeOffset.UtcNow));
                return;
            }
            if (name == nameof(NotifyWheelchairManualActivityUpdate))
            {
                session.SendPush(WheelchairManualGuideManager.BuildUpdate(session, DateTimeOffset.UtcNow));
                return;
            }
            if (name == nameof(NotifyGuildData))
            {
                session.SendPush(GuildModule.BuildLoginData(session));
                session.GuildIdentityReady = true;
                return;
            }
            if (name == nameof(NotifyGuildSignPlayerData))
            {
                session.SendPush(GuildModule.BuildSignLoginData(session));
                return;
            }
            if (name == nameof(NotifyGuildDormPlayerData))
            {
                session.SendPush(GuildDormModule.BuildLoginData(session));
                return;
            }
            if (name == nameof(NotifyGuildWarActivityData))
            {
                session.SendPush(GuildWarModule.BuildLoginData(session));
                return;
            }
            if (name == "NotifyExperimentData")
            {
                session.SendPush(name, SerializeStartupPayload(BuildExperimentPayload(session.stage)));
                return;
            }
            if (name == nameof(NotifyFestivalData))
            {
                session.SendPush(name, SerializeStartupPayload(BuildFestivalPayload(session.stage)));
                return;
            }
            if (name == "NotifySelfChoiceLottoData")
            {
                session.SendPush(name, SerializeStartupPayload(BuildSelfChoiceLottoPayload(session.player)));
                return;
            }
            if (name == "NotifyClientVersion")
            {
                session.SendPush(name, SerializeStartupPayload(new Dictionary<string, object?>
                {
                    ["Version"] = DocumentVersionFor(session),
                    ["KickOut"] = false
                }));
                return;
            }
            if (SupportedStartupPushPayloads.TryGetValue(name, out byte[]? supportedPayload))
                session.SendPush(name, supportedPayload);
        }




        private static int ResolveAssistCharacterId(Session session)
        {
            int savedAssistCharacterId = session.player.AssistCharacterId;
            if (savedAssistCharacterId != 0
                && session.character.Characters.Any(character => (int)character.Id == savedAssistCharacterId))
            {
                return savedAssistCharacterId;
            }

            int fallbackAssistCharacterId = (int)(session.character.Characters.FirstOrDefault()?.Id ?? 0);
            if (session.player.AssistCharacterId != fallbackAssistCharacterId)
                session.player.AssistCharacterId = fallbackAssistCharacterId;

            return fallbackAssistCharacterId;
        }

        private static NotifyArchiveLoginData BuildNotifyArchiveLoginData(Session session)
        {
            NotifyArchiveLoginData data = BuildNotifyArchiveLoginData(session.player);
            ArchiveStoryPvMailUnlocks archiveUnlocks = BuildArchiveStoryPvMailUnlocks(session);
            data.UnlockStoryDetails = archiveUnlocks.UnlockStoryDetails;
            data.UnlockPvDetails = archiveUnlocks.UnlockPvDetails;
            data.UnlockMails = archiveUnlocks.UnlockMails;
            return data;
        }

        private static NotifyArchiveLoginData BuildNotifyArchiveLoginData(Player player)
        {
            List<int> unlockComics = player.UnlockComics is { Count: > 0 }
                ? player.UnlockComics.Distinct().Order().ToList()
                : ArchiveDefaults.CreateDefaultUnlockedArchiveComics();
            int[] bossFirstNpcIds = SimulateTrainBossFirstNpcIdsCache.Value;
            uint[] bossIds = SimulateTrainBossIdsCache.Value;
            // A zero-count record unlocks the archive's main entry without claiming a kill.
            Dictionary<int, int> archiveMonsters = new(bossFirstNpcIds.Length + (player.ArchiveMonsterKills?.Count ?? 0));
            for (int i = 0; i < bossFirstNpcIds.Length; i++)
                archiveMonsters[bossFirstNpcIds[i]] = 0;
            if (player.ArchiveMonsterKills is not null)
            {
                foreach ((int npcId, int killed) in player.ArchiveMonsterKills)
                {
                    if (npcId > 0 && killed > 0)
                        archiveMonsters[npcId] = killed;
                }
            }

            List<NotifyArchiveLoginData.NotifyArchiveLoginDataMonster> monsters = new(archiveMonsters.Count);
            foreach ((int key, int val) in archiveMonsters)
                monsters.Add(new NotifyArchiveLoginData.NotifyArchiveLoginDataMonster { Id = checked((uint)key), Killed = val });
            monsters.Sort(static (a, b) => a.Id.CompareTo(b.Id));

            List<uint> monsterUnlockIds;
            if (player.ArchiveUnlocks.Count == 0)
            {
                monsterUnlockIds = [.. bossIds];
            }
            else
            {
                HashSet<uint> mIds = new(bossIds);
                for (int i = 0; i < player.ArchiveUnlocks.Count; i++)
                {
                    var row = player.ArchiveUnlocks[i];
                    if (row.Kind == "Monster")
                        mIds.Add(checked((uint)row.Id));
                }
                monsterUnlockIds = new List<uint>(mIds);
                monsterUnlockIds.Sort();
            }

            return new NotifyArchiveLoginData
            {
                Monsters = monsters,
                MonsterUnlockIds = monsterUnlockIds,
                WeaponUnlockIds = ArchiveModule.UnlockedIds(player, "Weapon"),
                AwarenessUnlockIds = ArchiveModule.UnlockedIds(player, "Awareness"),
                MonsterInfos = ArchiveModule.UnlockedIds(player, "MonsterInfo"),
                MonsterSkills = ArchiveModule.UnlockedIds(player, "MonsterSkill"),
                MonsterSettings = ArchiveModule.UnlockedIds(player, "MonsterSetting"),
                WeaponSettings = ArchiveModule.UnlockedIds(player, "WeaponSetting"),
                AwarenessSettings = ArchiveModule.UnlockedIds(player, "AwarenessSetting"),
                Equips = player.ArchiveEquipment.Select(row => new NotifyArchiveLoginData.NotifyArchiveLoginDataEquip
                {
                    Id = checked((uint)row.Id), Level = row.Level, Breakthrough = row.Breakthrough, ResonanceCount = row.ResonanceCount
                }).ToList(),
                UnlockComics = unlockComics,
                UnlockCgs = player.ArchiveUnlockedCgs.Order().Select(id => checked((uint)id)).ToList(),
                PartnerUnlockIds = player.ArchivePartnerUnlockIds.ToList(),
                PartnerSettings = player.ArchivePartnerSettings.ToList()
            };
        }

        private static NotifyEquipChipAutoRecycleSite BuildEquipChipAutoRecycleNotify(Player player) => new()
        {
            ChipRecycleSite = player.EquipChipAutoRecycleSite
        };

        // TODO: Move somewhere else, also split.
        static void DoLogin(Session session)
        {
            Session.ResetClientPacketNo(session.player.PlayerData.Id);
            DoLogin(session, updateLoginAccounting: true);
        }
        private static void ReconcileGatherRewardBaselines(Session session)
        {
            IReadOnlyDictionary<int, List<int>> baselineByChar = BaselineGatherRewardsByCharIdCache.Value;
            List<CharacterData> chars = session.character.Characters;
            for (int i = 0; i < chars.Count; i++)
            {
                if (baselineByChar.TryGetValue((int)chars[i].Id, out List<int>? rewardIds))
                {
                    for (int j = 0; j < rewardIds.Count; j++)
                        session.player.AddGatherReward(rewardIds[j]);
                }
            }
        }

        static void DoLogin(Session session, bool updateLoginAccounting)
        {
            bool requireCheckedSave = false;
            bool mutationsCompleted = false;
            // Buffer the entire login push stream so NotifyLogin only hits the socket once all
            // post-login payloads and cold table loads are done (client HeartbeatTimeout is 5s).
            using Session.DeferredPushScope deferredPushes = session.BeginDeferringPushes();
            try
            {
            using (session.player.BeginDeferredSave())
            {
            // Recover the frozen outcome before login accounting can save the player's document.
            Theatre6Module.ResumePending(session, forLogin: true);
            long currentTime = DateTimeOffset.Now.ToUnixTimeSeconds();
            long previousLastLoginTime = session.player.PlayerData.LastLoginTime;
            if (updateLoginAccounting)
                TaskModule.RecordLoginDay(session, currentTime);
            ReconcileGatherRewardBaselines(session);
            RepairProfileCosmeticRewards(session);
            session.player.NormalizeTeamPrefabs();
            session.ClampPlayerLevelToConfiguredMaximum();
            (ActivityResultNotify? arenaResult, NotifyArenaActivity arenaActivity) = ArenaModule.ReconcileLogin(session);
            // The login payload below carries the settled state, so no ChangeDay push here.
            StrongholdModule.Reconcile(session, DateTimeOffset.UtcNow, push: false);
            StrongholdModule.PrepareLogin(session.player);
            requireCheckedSave = PartnerModule.RefreshArchive(session.player, session.character);
            ArchiveCgModule.Reconcile(session, notify: false);
            ArchiveModule.ReconcileEquipment(session);


            // Reconcile before NotifyLogin so repaired equipped head ids are present in the login
            // payload; the returned timeout state is pushed AFTER NotifyLogin (retail order).
            NotifyHeadTimeout? headTimeout = PlayerModule.ReconcileHeadTimeouts(session, DateTimeOffset.UtcNow);

            TheatreModule.PrepareLogin(session);
            Theatre3Module.PrepareLogin(session);
            Theatre4Module.PrepareLogin(session);
            Theatre5Module.PrepareLogin(session);
            Theatre6Module.PrepareLogin(session);
            Theatre6PvpModule.RecoverPendingDefense(session);
            NotifyLogin notifyLogin = BuildNotifyLogin(session, currentTime);


            NotifyAssistData notifyAssistData = new()
            {
                AssistData = new()
                {
                    AssistCharacterId = (uint)ResolveAssistCharacterId(session)
                }
            };

            NotifyChatLoginData notifyChatLoginData = new()
            {
                RefreshTime = ProcessStartUnixSeconds,
                UnlockEmojis = session.character.GetUnlockedEmojis(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            };

            PassportModule.PrepareLogin(session);
            BfrtModule.ReconcileTaskStages(session);
            NotifyTaskData notifyTaskData = new()
            {
                TaskData = new()
                {
                    NewbieHonorReward = session.player.MissionProgress.NewbieHonorReward,
                    NewbieUnlockPeriod = 7,
                    Course = session.stage.Course,
                    FinishedTasks = TaskModule.BuildFinishedTaskIds(session),
                    NewPlayerRewardRecord = session.player.MissionProgress.NewPlayerRewardRecords,
                    NewbieRecvProgress = session.player.MissionProgress.NewbieRewardRecords,
                    WeeklyTaskActivenessProgress = session.player.MissionProgress.WeeklyTaskActivenessProgress,
                    Tasks = TaskModule.BuildLoginTasks(session),
                }
            };
            NotifyGatherRewardList notifyGatherRewardList = new()
            {
                GatherRewards = session.player.GatherRewards
            };

            NotifyBirthdayPlot notifyBirthdayPlot = new()
            {
                IsChange = session.player.PlayerData.Birthday is null ? 0 : 1,
                SingleStoryIds = FavorMemoryModule.BirthdayStoryIds(session.player)
            };

            NotifyNewPlayerTaskStatus notifyNewPlayerTaskStatus = new()
            {
                NewPlayerTaskActiveDay = session.player.PlayerData.NewPlayerTaskActiveDay,
                NewPlayerTaskActiveUi = session.player.PlayerData.NewPlayerTaskActiveUi
            };
            NotifyPayInfo notifyPayInfo = PayModule.BuildNotifyPayInfo(session.player,
                session.ClientApplicationVersion, session.ClientDocumentVersion);
            PayModule.GrantMailDailyRewards(session, sendPush: false);
            long mailNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            bool mailStateChanged = MailModule.EnsureSystemMails(session.player, mailNow, session.IsHosted)
                | MailModule.ReconcileExpiry(session.player, mailNow);
            NotifyMails notifyMails = MailModule.BuildNotifyMails(session.player, mailNow);
            requireCheckedSave |= mailStateChanged;
            NotifyFunctionalEntranceData notifyFunctionalEntranceData = BuildFunctionalEntranceData(session.player);
            PurchaseDailyNotify purchaseDailyNotify = BuildPurchaseDailyNotify(session.player, mailNow);
            PayModule.AddSignInNotifications(purchaseDailyNotify, session.player);
            foreach (uint id in session.player.PurchaseDailyPasses.Keys)
                if (PayModule.RemainingDays(session.player, id) > 0
                    && session.player.PurchaseDailyPasses[id].LastClaimDay < PayModule.PurchaseDay())
                    purchaseDailyNotify.DailyRewardInfoList.Add(new Dictionary<string, object> { ["Id"] = id });
            NotifyPurchaseRecommendConfig purchaseRecommendConfig = BuildPurchaseRecommendConfig();
            // Seed the manual before NotifyLogin fires login-complete; the late full push refreshes Lotto/Purchase after cache initialization.
            session.SendPush(WheelchairManualModule.BuildPayload(session, DateTimeOffset.UtcNow));
            SendNotifyLogin(session, notifyLogin);
            if (headTimeout is not null)
            {
                session.SendPush(headTimeout);
                if (PlayerModule.BuildRestoredGroupHeadInfos(session, headTimeout, DateTimeOffset.UtcNow) is { } restoredGroupHeads)
                    session.SendPush(restoredGroupHeads);
            }
            session.SendPush(notifyPayInfo);
            session.SendPush(notifyMails);
            session.SendPush(new NotifyEquipChipGroupList
            {
                ChipGroupDataList = session.player.EquipChipGroups
            });
            session.SendPush(BuildEquipChipAutoRecycleNotify(session.player));
            session.SendPush(new NotifyEquipGuideData()
            {
                EquipGuideData = session.player.EquipGuideData ?? new()
            });
            session.SendPush(BuildNotifyArchiveLoginData(session));
            session.SendPush(AwarenessModule.BuildLoginData(session.player));
            session.SendPush(notifyChatLoginData);
            session.SendPush(SocialModule.BuildLoginData(session.player));
            session.SendPush(notifyTaskData);
            session.SendPush(TaskModule.BuildActivenessStatus(session));
            session.SendPush(notifyNewPlayerTaskStatus);
            if (IsNewBusinessDay(previousLastLoginTime, currentTime))
                SignInModule.SendSignInResetPush(session, DateTimeOffset.UtcNow);
            session.SendPush(BuildRegressionLoginData());
            session.SendPush(new NotifyAllRedEnvelope());
            session.SendPush(ProfileShowcaseModule.LoginData(session));
            session.SendPush(BuildBfrtLoginData(session.player));
            session.SendPush(BiancaTheatreModule.BuildLoginData(session, DateTimeOffset.UtcNow));
            BiancaTheatreModule.SendRecoveredSettlement(session);
            session.SendPush(Theatre3Module.BuildLoginData(session));
            Theatre3Module.SendRecoveredSettlement(session);
            FangKuaiModule.SendLoginData(session);
            PunishaarModule.SendLoginData(session);
            TransfiniteTowerModule.SendLoginData(session);
            TransfiniteTowerModule.ResumeRankReward(session);
            MineSweepingModule.Resume(session);
            TeamRecommendModule.SendLoginState(session);
            session.SendPush(new NotifyWorkNextRefreshTime()
            {
                NextRefreshTime = NextDailyRefreshTime()
            });
            session.SendPush(DormModule.BuildLoginData(session));
            session.SendPush(TRPGModule.BuildLoginData(session));
            session.SendPush(BuildMedalLoginData(session.player));
            session.SendPush(ExploreModule.BuildLoginData(session.player));
            session.SendPush(notifyGatherRewardList);
            SendEmptyStartupPush(session, "NotifyNewActivityCalendarData");
            session.SendPush(notifyAssistData);
            SendEmptyStartupPush(session, "NotifyDlcFightCharacterId");
            SendEmptyStartupPush(session, "NotifyDlcChipFormDataList");
            SendEmptyStartupPush(session, "NotifyDlcChipAssistChipId");
            session.SendPush(Theatre5Module.BuildLoginData(session));
            NotifyTheatre6ActivityData? theatre6Data = Theatre6Module.BuildNotify(session.player);
            if (theatre6Data is not null)
            {
                session.SendPush(theatre6Data);
                Theatre6Module.PushLoginExtras(session);
            }
            session.SendPush(session.character.BuildNameplateLoginData());
            SendEmptyStartupPush(session, "NotifyGuildDormPlayerData");
            session.SendPush(BuildChatBoardLoginData(session.player));
            SendEmptyStartupPush(session, "NotifyHoldRegressionData");
            SendEmptyStartupPush(session, "NotifyHoldRegressionIgnoreChannel");
            SendEmptyStartupPush(session, "NotifyBountyTaskInfo");
            SendCurrentEventTaskBatch(session, CurrentEventTaskBatchBounty);
            session.SendPush(new NotifyFiveTwentyRecord());
            session.SendPush(purchaseDailyNotify);
            session.SendPush(purchaseRecommendConfig);
            session.SendPush(DrawTicketManager.BuildNotify(session.player));
            SendEmptyStartupPush(session, "NotifyLoginItemCollectionData");
            session.SendPush(BigWorld.BigWorldModule.BuildMainRedPoint(session.player));
            session.SendPush(BigWorld.BigWorldModule.BuildExternalRequiredPlayerData(session.player));
            session.SendPush(PayModule.BuildAccumulatedPayData(session.player));
            SendEmptyStartupPush(session, "NotifyAccumulateExpendData");
            if (arenaResult is not null)
                session.SendPush(arenaResult);
            session.SendPush(arenaActivity);
            SendCurrentEventTaskBatch(session, ArenaModule.CurrentTaskIds(session.player));
            session.SendPush(new NotifyFubenPrequelData() { FubenPrequelData = new() { RewardedStages = session.stage.PrequelRewardedStages } });
            session.SendPush(new NotifyPrequelChallengeRefreshTime() { NextRefreshTime = NextDailyRefreshTime() });
            session.SendPush(new NotifyDailyFubenLoginData() { RefreshTime = NextDailyRefreshTime(), Records = BuildDailyFubenRecords(session) });
            session.SendPush(notifyBirthdayPlot);
            FavorMemoryModule.SendLoginPushes(session);
            BountyChallengeModule.SendStartupPushes(session);
            session.SendPush(BuildNotifyBriefStoryData(session.player));
            session.SendPush(CerberusGameModule.BuildNotify(session));
            if (MaintainerActionModule.BuildNotify(session) is { } maintainerAction)
                session.SendPush(maintainerAction);
            SkyTowerModule.SendLoginPushes(session);
            TowerModule.PrepareLogin(session);
            SendEmptyStartupPush(session, "NotifyClickClearData");
            SendEmptyStartupPush(session, "NotifyClientVersion");
            SendEmptyStartupPush(session, "NotifyColorTableActivityData");
            SendEmptyStartupPush(session, "NotifyCommunityData");
            Version47EventModule.SendLoginPushes(session, Version47EventModule.Clock());
            AnniversaryPreHeatingModule.SendLoginPush(session, AnniversaryPreHeatingModule.Clock());
            SendEmptyStartupPush(session, "NotifyCoupletData");
            session.SendPush(CourseModule.BuildLoginData(session.player));
            SendEmptyStartupPush(session, "NotifyDoomsdayDbChange");
            session.SendPush(BuildActivityDrawListPayload(session.player));
            session.SendPush(BuildActivityDrawGroupCountPayload(session.player));
            SendEmptyStartupPush(session, "NotifyEscapeData");
            SendEmptyStartupPush(session, "NotifyExperimentData");
            NotifyFashionStoryData fashionStoryData = FashionStoryModule.BuildNotify(session);
            if (fashionStoryData.ActivityId > 0)
                session.SendPush(fashionStoryData);
            session.SendPush(HitMouseModule.BuildNotifyHitMouseData(session.player));
            session.SendPush(PacMan2Module.BuildLoginData(session.player, DateTimeOffset.UtcNow));
            if (ReformModule.BuildLoginData(session.player, DateTimeOffset.UtcNow) is { } reformData)
                session.SendPush(reformData);
            if (SmallRewardsModule.BuildVersionGiftNotify(session.player, DateTimeOffset.UtcNow) is { } versionGiftData)
                session.SendPush(versionGiftData);
            session.SendPush(SmallRewardsModule.BuildShopNotify(session, DateTimeOffset.UtcNow));
            DyeMergeStagesRecordNotify dyeMergeData = DyeMergeModule.BuildNotify(session.player);
            if (dyeMergeData.ActivityId > 0)
                session.SendPush(dyeMergeData);
            session.SendPush(BossInshotModule.BuildNotifyBossInshotData(session.player));
            session.SendPush(BossInshotModule.BuildNotifyBossInshotPlayback(session.player));
            session.SendPush(BossModule.BuildLoginData(session.player, currentTime));
            NotifyBossActivityData? bossActivityData = BossModule.BuildActivityLoginData(session);
            if (bossActivityData is not null)
                session.SendPush(bossActivityData);
            SendEmptyStartupPush(session, "NotifyFestivalData");
            SendEmptyStartupPush(session, "NotifyKotodamaData");
            SendEmptyStartupPush(session, "NotifyMazeData");
            SendEmptyStartupPush(session, "NotifyMechanismDataDb");
            StudyProgressModule.SendLoginState(session);
            session.SendPush(TrialModule.BuildLoginData(session.player));
            session.SendPush(notifyFunctionalEntranceData);
            session.SendPush(DrawModule.BuildNotifyDrawCanLiverData(session.player));
            session.SendPush(DrawModule.BuildNotifyDateALiveDraw());
            SendEmptyStartupPush(session, "NotifyGame2048DataDb");
            session.SendPush(SmallRewardsModule.BuildGameCollectionNotify());
            SendCurrentEventTaskBatch(session, RetroArcadeTaskBatchEntry);
            SendEmptyStartupPush(session, "NotifyGoldenMinerGameInfo");
            SendEmptyStartupPush(session, "NotifyGuildSignPlayerData");
            SendEmptyStartupPush(session, "NotifyItemRestrictLoginData");
            session.SendPush(LifeTreeModule.BuildNotifyLifeTreeData(session.player));
            session.SendPush(GachaManager.BuildSelfChoicePayload(session.player));
            SendEmptyStartupPush(session, "NotifySelfChoiceLottoData");
            session.SendPush(CollectionMiscModule.BuildLoginData(session.player, DateTimeOffset.UtcNow));
            SendEmptyStartupPush(session, "NotifyNonogramData");
            SendEmptyStartupPush(session, "NotifyPivotCombatData");
            session.SendPush(LoadingModule.BuildLoginData(session.player));
            session.SendPush(RepeatChallengeModule.BuildLoginData(session.player));
            session.SendPush(ChatSocialModule.BuildReportData(session.player));
            session.SendPush(SameColorGameModule.BuildLoginData(session.player));
            session.SendPush(StrongholdModule.BuildLoginData(session.player));
            SendEmptyStartupPush(session, "NotifySucceedBossData");
            SendEmptyStartupPush(session, "NotifyTaikoMasterData");
            session.SendPush(TheatreModule.BuildLoginData(session));
            TheatreModule.SendRecoveredSettlement(session);
            SendCurrentEventTaskBatch(session, RetroArcadeTaskBatchPostTaikoA);
            SendCurrentEventTaskBatch(session, RetroArcadeTaskBatchPostTaikoB);
            NotifyTransfiniteData transfiniteData = TransfiniteModule.BuildNotify(session.player);
            if (transfiniteData.TransfiniteData is not null)
                session.SendPush(transfiniteData);
            SendEmptyStartupPush(session, "NotifyTurntableData");
            session.SendPush(new NotifyVoteData { VoteAlarmDic = session.player.VoteAlarmData });
            SendEmptyStartupPush(session, "NotifyWheelchairManualActivity");
            session.SendPush(Theatre4Module.BuildLoginData(session));
            Theatre4Module.SendRecoveredSettlement(session);
            SendEmptyStartupPush(session, "NotifyRestaurantData");
            SendEmptyStartupPush(session, "NotifyBlackRockChessData");
            SendCurrentEventTaskBatch(session, RetroArcadeTaskBatchPostSubModesA);
            SendCurrentEventTaskBatch(session, RetroArcadeTaskBatchPostSubModesB);
            SendCurrentEventTaskBatch(session, RetroArcadeTaskBatchPostSubModesC);
            SendEmptyStartupPush(session, "NotifyReviewConfig");
            PassportModule.ReconcileAndPushLogin(session);
            MentorModule.SendLoginPushes(session);
            DlcRelinkModule.SendLoginNotify(session);
            RaceModule.SendLoginNotifies(session);
            CommanderModule.SendLoginNotify(session);
            SendEmptyStartupPush(session, "NotifyGuildData");
            session.SendPush(notifyMails);
            // Seed the home world-chat marquee during the login push stream (before the home
            // UI builds). Retail relies on live player traffic to populate it, which a
            // single-player private server never has; without a message present at home-build
            // time the client never creates the marquee component. (Regressed when the payload
            // integration moved world-chat delivery to the EnterWorldChatRequest response.)
            session.SendPush(BuildLoginWorldChat(session));
            SendEmptyStartupPush(session, "NotifyGuildWarActivityData");
            SendEmptyStartupPush(session, "NotifyWheelchairManualActivityUpdate");

            ChatModule.FlushPendingLoginChat(session);
            mutationsCompleted = true;
            }
            if (requireCheckedSave)
                session.player.SaveChecked();
            else
                session.player.Save();
            deferredPushes.Flush();
            }
            catch
            {
                // Never flush partially-reconciled mutations on mid-login failure; leave durable DB state intact.
                if (!mutationsCompleted)
                    session.player.DiscardDeferredSave();
                throw;
            }
        }

        /// <summary>
        /// Pre-warms the heaviest login TSV tables on a background thread at server startup so
        /// the first login on slower disks doesn't stall cold-loading ~150 tables sequentially.
        /// </summary>
        internal static void WarmLoginTables(CancellationToken cancellationToken = default)
        {
            Action[] warmers =
            [
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.character.CharacterTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.character.skill.CharacterSkillTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.character.skill.CharacterSkillGroupTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.character.skill.CharacterSkillUpgradeTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.character.skill.CharacterSkillLevelEffectTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.character.quality.CharacterQualityTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.character.grade.CharacterGradeTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.equip.EquipTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.equip.EquipBreakThroughTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.item.ItemTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.fashion.FashionTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.fashion.FashionColorTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.headportrait.HeadPortraitTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.reward.RewardTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.reward.RewardGoodsTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.fuben.StageTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.fight.npc.NpcTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.attrib.AttribTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.attrib.AttribPoolTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.config.ConfigTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.functional.FunctionalOpenTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.activity.ActivityScheduleTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.condition.ConditionTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.draw.DrawServerCatalogTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.draw.DrawServerRuleTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.client.draw.DrawAimProbabilityTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.client.draw.DrawSceneTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.fuben.bosssingle.BossSingleGradeTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.fuben.bosssingle.BossSingleGroupTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.fuben.bosssingle.BossSingleSectionTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.dormitory.furniture.FurnitureTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.dormitory.DormTemplateTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.statussyncfight.quest.DlcQuestObjectiveTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.signin.SignInTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.player.PlayerTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.share.partner.PartnerTable>(),
                static () => TableReaderV2.Parse<AscNet.Table.V2.client.wheelchairmanual.WheelchairManualTabsTable>(),
            ];
            try
            {
                Parallel.ForEach(
                    warmers,
                    new ParallelOptions
                    {
                        CancellationToken = cancellationToken,
                        MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 4)
                    },
                    static warm =>
                    {
                        try { warm(); }
                        catch (Exception ex) { Server.log.Warn($"Login table warmup failed: {ex.GetType().Name}: {ex.Message}"); }
                    });
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>The home marquee: the free notice always, plus the hosted warning when the player is not on a loopback session.</summary>
        internal static NotifyWorldChat BuildLoginWorldChat(Session session)
        {
            string region = FreeNotice.RegionOf(session.player);
            NotifyWorldChat loginWorldChat = new();
            loginWorldChat.ChatMessages.Add(ChatModule.MakeLuciaWorldMessage(
                ServerText.LoginGreeting(region, session.player.PlayerData.Name, FreeNotice.FreeText(region)), region));
            if (session.IsHosted)
                loginWorldChat.ChatMessages.Add(ChatModule.MakeLuciaWorldMessage(FreeNotice.HostedText(region), region));
            loginWorldChat.ChatMessages.AddRange(ChatModule.BuildLoginWorldChatHistory(session));
            return loginWorldChat;
        }

        private static void RepairProfileCosmeticRewards(Session session)
        {
            List<int> claimedGatherRewards = session.player.GatherRewards;
            IReadOnlyDictionary<int, int> rewardsWithId = ExhibitionRewardIdsWithRewardCache.Value;
            bool fashionChanged = false;
            List<HeadPortraitList> repairedHeads = [];
            for (int i = 0; i < claimedGatherRewards.Count; i++)
            {
                if (!rewardsWithId.TryGetValue(claimedGatherRewards[i], out int rewardId))
                    continue;
                foreach (var rewardGoods in RewardHandler.GetRewardGoods(rewardId))
                {
                    switch (RewardHandler.GetRewardType(rewardGoods))
                    {
                        case RewardType.Fashion:
                            fashionChanged |= RewardHandler.UnlockFashionReward(
                                rewardGoods.TemplateId,
                                session,
                                headPortraits: repairedHeads);
                            break;
                        case RewardType.HeadPortrait:
                            RewardHandler.UnlockHeadPortraitReward(
                                rewardGoods.TemplateId,
                                session,
                                repairedHeads);
                            break;
                    }
                }
            }

            int[] initHeadIds = InitHeadPortraitIdsCache.Value;
            for (int i = 0; i < initHeadIds.Length; i++)
                RewardHandler.UnlockHeadPortraitReward(initHeadIds[i], session, repairedHeads);

            IReadOnlyDictionary<int, FashionTable> fashions =
                TableReaderV2.GetOrBuildIndex<FashionTable, int>("Id", static fashion => fashion.Id);
            List<FashionList> ownedFashions = session.character.Fashions;
            for (int i = 0; i < ownedFashions.Count; i++)
            {
                FashionList ownedFashion = ownedFashions[i];
                if (!ownedFashion.IsLock
                    && ownedFashion.Id <= int.MaxValue
                    && fashions.TryGetValue((int)ownedFashion.Id, out FashionTable? fashion))
                {
                    RewardHandler.UnlockHeadPortraitReward(fashion.GiftId ?? 0, session, repairedHeads);
                }
            }

            EvolutionHeadPortraitModule.ReconcileOwnedCharacters(session, repairedHeads);

            if (fashionChanged)
                session.character.Save();
        }


        private static LoginCharacterList ToLoginCharacter(CharacterData character)
        {
            return new LoginCharacterList
            {
                Id = character.Id,
                Level = character.Level,
                Exp = character.Exp,
                Quality = character.Quality,
                InitQuality = character.InitQuality,
                Star = character.Star,
                Grade = character.Grade,
                SkillList = character.SkillList.Select(skill => new SkillList
                {
                    Id = skill.Id,
                    Level = skill.Level
                }).ToList(),
                EnhanceSkillList = character.EnhanceSkillList.Cast<dynamic>().ToList(),
                MagicList = character.MagicList,
                FashionId = character.FashionId,
                RandomFashion = character.RandomFashion,
                CreateTime = character.CreateTime,
                TrustLv = character.TrustLv,
                TrustExp = character.TrustExp,
                Ability = character.Ability,
                LiberateLv = character.LiberateLv,
                NewFlag = character.NewFlag,
                CollectState = character.CollectState,
                IsEnhanceSkillNotice = character.IsEnhanceSkillNotice,
                CharacterType = character.CharacterType,
                LiberateAureoleId = character.LiberateAureoleId,
                CharacterHeadInfo = new()
                {
                    HeadFashionId = character.CharacterHeadInfo?.HeadFashionId ?? 0,
                    HeadFashionType = character.CharacterHeadInfo?.HeadFashionType ?? 0
                }
            };
        }
    }
}
