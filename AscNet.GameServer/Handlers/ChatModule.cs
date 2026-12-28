using System.Collections.Concurrent;
using AscNet.Common.MsgPack;
using AscNet.Common;
using AscNet.Common.Util;
using AscNet.GameServer.Commands;
using AscNet.Table.V2.share.chat;
using MessagePack;

namespace AscNet.GameServer.Handlers
{
    #region MsgPackScheme
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    [MessagePackObject(true)]
    public class ReportBanChatRequest
    {
        public int Times { get; set; }
    }

    [MessagePackObject(true)]
    public class ReportBanChatResponse
    {
        public int Code { get; set; }
    }

    [MessagePackObject(true)]
    public class EnterWorldChatRequest
    {
    }

    [MessagePackObject(true)]
    public class GetWorldChannelInfoRequest
    {
    }

    [MessagePackObject(true)]
    public class SelectChatChannelRequest
    {
        public int ChannelId { get; set; }
    }
    
    [MessagePackObject(true)]
    public class SelectChatChannelResponse
    {
        public int Code { get; set; }
    }
    
    [MessagePackObject(true)]
    public class GetEmojiPackageIdResponse
    {
        public int Code { get; set; }
        public List<int> OrderEmojiPackageIds { get; set; } = new();
    }
    
    [MessagePackObject(true)]
    public class SendChatRequest
    {
        public ChatData ChatData { get; set; }
        public List<long> TargetIdList { get; set; } = new();
    }
    
    [MessagePackObject(true)]
    public class SendChatResponse
    {
        public int Code { get; set; }
        public long RefreshTime { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyChatMessage
    {
        public int MessageId { get; set; }
        public ChatChannelType ChannelType { get; set; }
        public ChatMsgType MsgType { get; set; }
        public long SenderId { get; set; }
        public long TargetId { get; set; }
        public int Icon { get; set; }
        public int HeadFrameId { get; set; }
        public long CreateTime { get; set; }
        public string? NickName { get; set; }
        public int NameplateId { get; set; }
        public string? Content { get; set; }
        public string? CustomContent { get; set; }
        public int GiftId { get; set; }
        public int GiftCount { get; set; }
        public ChatGiftState GiftStatus { get; set; }
        public int CurrMedalId { get; set; }
        public object? BabelTowerTitleInfo { get; set; }
        public int GuildRankLevel { get; set; }
        public string? GuildName { get; set; }
        public int MentorType { get; set; }
        public int CollectWordId { get; set; }
        public int ChatBoardId { get; set; }
        public DlcRoomRecruitInfo? DlcRoomRecruitInfo { get; set; }
    }
    
    [MessagePackObject(true)]
    public class NotifyWorldChat
    {
        public List<ChatData> ChatMessages { get; set; } = new();
    }
    
    [MessagePackObject(true)]
    public class ChatData
    {
        public int MessageId { get; set; }
        public ChatChannelType ChannelType { get; set; }
        public ChatMsgType MsgType { get; set; }
        public long SenderId { get; set; }
        public int Icon { get; set; }
        public int HeadFrameId { get; set; }
        public string NickName { get; set; }
        public long TargetId { get; set; }
        public long CreateTime { get; set; }
        public string? Content { get; set; }
        public int GiftId { get; set; }
        public int GiftCount { get; set; }
        public ChatGiftState GiftStatus { get; set; }
        public bool IsRead { get; set; }
        public int CurrMedalId { get; set; }
        public int BabelTowerLevel { get; set; }
        public int BabelTowerTitleId { get; set; }
        public int GuildRankLevel { get; set; }
        public string? GuildName { get; set; }
        public int CollectWordId { get; set; }
        public int NameplateId { get; set; }
        public int ChatBoardId { get; set; }
        public DlcRoomRecruitInfo? DlcRoomRecruitInfo { get; set; }
    }

    public enum ChatChannelType
    {
        System = 1,
        World = 2,
        Private = 3,
        Room = 4,
        Battle = 5,
        Guild = 6,
        Mentor = 7,
    }

    public enum ChatMsgType
    {
        Normal = 1,
        Emoji = 2,
        Gift = 3,
        Tips = 4,
        RoomMsg = 5,
        System = 6,
        SpringFestival = 7,
        DlcRoomMsg = 8,
        DlcRoomRecruit = 9,
    }

    public enum ChatGiftState {
        None = 0,
        WaitReceive = 1, 
        Received = 2, 
        Fetched = 3, 
    }
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
#endregion

    internal class ChatModule
    {
        // Internal/P2P world channels are 1-based (1..=8, matching UI channels 1..7 + Recruit channel 8).
        // PGR wire RPCs (EnterWorldChatResponse, GetWorldChannelInfoResponse, SelectChatChannelRequest) are 0-based (0..=7).
        internal const int DefaultWorldChannelId = 1;
        private const int MinWorldChannelId = 1;
        private const int MaxWorldChannelId = 8;
        internal const int RecruitWorldChannelId = MaxWorldChannelId;
        private static readonly int[] WorldRecruitChannelIds = [DefaultWorldChannelId, RecruitWorldChannelId];
        private const int MaxWorldHistoryPerChannel = 50;
        private const int ChatChannelNotExist = 20033013;
        private sealed record WorldChatHistoryEntry(string Key, bool IsLocalSelf, long LocalSenderId, NotifyChatMessage Message);

        private static readonly ConcurrentDictionary<long, int> SelectedWorldChannels = new();
        private static readonly object WorldHistoryLock = new();
        private static readonly Dictionary<int, List<WorldChatHistoryEntry>> WorldChatHistory = new();
        private static readonly Dictionary<long, HashSet<string>> DeliveredWorldHistoryKeys = new();
        private static long _localWorldChatSeq;

        internal static void ClearChannelSelection(long playerId)
        {
            lock (WorldHistoryLock)
            {
                SelectedWorldChannels.TryRemove(playerId, out _);
                DeliveredWorldHistoryKeys.Remove(playerId);
            }
        }

        internal static void ClearWorldChatHistoryForTests()
        {
            lock (WorldHistoryLock)
            {
                WorldChatHistory.Clear();
                DeliveredWorldHistoryKeys.Clear();
            }
        }

        private static bool IsSlashCommandMessage(ChatMsgType msgType, string? content) =>
            msgType == ChatMsgType.Normal && content?.TrimStart('\r', '\n').StartsWith('/') == true;

        private static ChatData ToChatData(NotifyChatMessage msg, long senderId) => new()
        {
            MessageId = msg.MessageId,
            ChannelType = ChatChannelType.World,
            MsgType = msg.MsgType,
            SenderId = senderId,
            Icon = msg.Icon,
            HeadFrameId = msg.HeadFrameId,
            NickName = msg.NickName ?? string.Empty,
            TargetId = msg.TargetId,
            CreateTime = msg.CreateTime,
            Content = msg.Content ?? (msg.DlcRoomRecruitInfo is not null ? msg.DlcRoomRecruitInfo.Title ?? string.Empty : null),
            GiftId = msg.GiftId,
            GiftCount = msg.GiftCount,
            GiftStatus = msg.GiftStatus,
            CurrMedalId = msg.CurrMedalId,
            GuildRankLevel = msg.GuildRankLevel,
            GuildName = msg.GuildName,
            CollectWordId = msg.CollectWordId,
            NameplateId = msg.NameplateId,
            ChatBoardId = msg.ChatBoardId,
            DlcRoomRecruitInfo = msg.DlcRoomRecruitInfo
        };

        private static bool UpsertWorldHistoryLocked(
            int channelId,
            string key,
            bool isLocalSelf,
            long localSenderId,
            NotifyChatMessage message)
        {
            if (channelId < MinWorldChannelId || channelId > MaxWorldChannelId)
                return false;
            if (IsSlashCommandMessage(message.MsgType, message.Content))
                return false;
            if (!WorldChatHistory.TryGetValue(channelId, out List<WorldChatHistoryEntry>? list))
            {
                list = [];
                WorldChatHistory[channelId] = list;
            }
            if (list.Any(e => e.Key == key))
                return false;
            if (isLocalSelf && key.StartsWith("p2p:", StringComparison.Ordinal))
            {
                int matchIdx = list.FindIndex(e =>
                    e.Key.StartsWith("local:", StringComparison.Ordinal)
                    && e.IsLocalSelf
                    && e.Message.MsgType == message.MsgType
                    && string.Equals(e.Message.Content ?? string.Empty, message.Content ?? string.Empty, StringComparison.Ordinal)
                    && (message.MsgType != ChatMsgType.DlcRoomRecruit
                        || (string.Equals(e.Message.DlcRoomRecruitInfo?.RoomId, message.DlcRoomRecruitInfo?.RoomId, StringComparison.Ordinal)
                            && e.Message.DlcRoomRecruitInfo?.Version == message.DlcRoomRecruitInfo?.Version))
                    && Math.Abs(e.Message.CreateTime - message.CreateTime) <= 5);
                if (matchIdx >= 0)
                    return false;
            }
            list.Add(new WorldChatHistoryEntry(key, isLocalSelf, localSenderId, message));
            list.Sort((a, b) =>
            {
                int cmp = a.Message.CreateTime.CompareTo(b.Message.CreateTime);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Key, b.Key);
            });
            if (list.Count > MaxWorldHistoryPerChannel)
                list.RemoveRange(0, list.Count - MaxWorldHistoryPerChannel);
            return list.Any(e => e.Key == key);
        }

        private static void PruneDeliveredKeysLocked(long playerId, HashSet<string> delivered)
        {
            if (delivered.Count <= MaxWorldHistoryPerChannel * 8)
                return;
            HashSet<string> active = new(StringComparer.Ordinal);
            foreach (List<WorldChatHistoryEntry> list in WorldChatHistory.Values)
            {
                foreach (WorldChatHistoryEntry entry in list)
                    active.Add(entry.Key);
            }
            delivered.IntersectWith(active);
        }

        private static List<ChatData> TakeHistoryLocked(long playerId, int channelId, bool replayAll)
        {
            if (!WorldChatHistory.TryGetValue(channelId, out List<WorldChatHistoryEntry>? list) || list.Count == 0)
                return [];
            if (!DeliveredWorldHistoryKeys.TryGetValue(playerId, out HashSet<string>? delivered))
            {
                delivered = new HashSet<string>(StringComparer.Ordinal);
                DeliveredWorldHistoryKeys[playerId] = delivered;
            }
            PruneDeliveredKeysLocked(playerId, delivered);
            List<ChatData> results = [];
            foreach (WorldChatHistoryEntry entry in list)
            {
                bool isNew = delivered.Add(entry.Key);
                if (!replayAll && !isNew)
                    continue;
                long senderId = entry.LocalSenderId > 0
                    ? entry.LocalSenderId
                    : (entry.IsLocalSelf ? playerId : entry.Message.SenderId);
                results.Add(ToChatData(entry.Message, senderId));
            }
            return results;
        }

        private static string BuildP2PWorldHistoryKey(int channelId, NotifyChatMessage message, string? msgId) =>
            string.IsNullOrWhiteSpace(msgId)
                ? $"p2p:ch{channelId}:{message.SenderId}:{message.CreateTime}:{(int)message.MsgType}:{message.DlcRoomRecruitInfo?.RoomId}:{message.DlcRoomRecruitInfo?.Version}:{message.Content}"
                : $"p2p:ch{channelId}:{msgId}";

        private static NotifyChatMessage NormalizeLocalWorldRecruitMessage(NotifyChatMessage message)
        {
            string content = message.Content ?? message.DlcRoomRecruitInfo?.Title ?? string.Empty;
            string nickName = message.NickName ?? string.Empty;
            long createTime = message.CreateTime > 0
                ? message.CreateTime
                : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (message.ChannelType == ChatChannelType.World
                && message.Content is not null
                && message.NickName is not null
                && message.CreateTime > 0)
                return message;

            return new NotifyChatMessage
            {
                MessageId = message.MessageId,
                ChannelType = ChatChannelType.World,
                MsgType = message.MsgType,
                SenderId = message.SenderId,
                TargetId = message.TargetId,
                Icon = message.Icon,
                HeadFrameId = message.HeadFrameId,
                CreateTime = createTime,
                NickName = nickName,
                NameplateId = message.NameplateId,
                Content = content,
                CustomContent = message.CustomContent,
                GiftId = message.GiftId,
                GiftCount = message.GiftCount,
                GiftStatus = message.GiftStatus,
                CurrMedalId = message.CurrMedalId,
                BabelTowerTitleInfo = message.BabelTowerTitleInfo,
                GuildRankLevel = message.GuildRankLevel,
                GuildName = message.GuildName,
                MentorType = message.MentorType,
                CollectWordId = message.CollectWordId,
                ChatBoardId = message.ChatBoardId,
                DlcRoomRecruitInfo = message.DlcRoomRecruitInfo
            };
        }

        internal static void PublishLocalWorldChat(Session senderSession, int channelId, NotifyChatMessage message) =>
            PublishLocalWorldChatToChannels(senderSession, [channelId], message);

        // AscNet policy: publish World Relink recruitment cards to both CH1 (default) and CH8 (Recruit)
        // so players idling in CH1 see live recruitment cards without losing CH8 Recruit channel parity.
        internal static void PublishLocalWorldRecruitChat(Session senderSession, NotifyChatMessage message)
        {
            if (message is null
                || message.MsgType != ChatMsgType.DlcRoomRecruit
                || message.DlcRoomRecruitInfo is null)
                return;

            PublishLocalWorldChatToChannels(senderSession, WorldRecruitChannelIds, NormalizeLocalWorldRecruitMessage(message));
        }

        private static void PublishLocalWorldChatToChannels(
            Session senderSession,
            ReadOnlySpan<int> channelIds,
            NotifyChatMessage message)
        {
            if (senderSession.player is not { } senderPlayer
                || channelIds.IsEmpty
                || IsSlashCommandMessage(message.MsgType, message.Content))
                return;

            List<int> validChannels = new(channelIds.Length);
            foreach (int channelId in channelIds)
            {
                if (channelId < MinWorldChannelId || channelId > MaxWorldChannelId)
                    continue;
                if (!validChannels.Contains(channelId))
                    validChannels.Add(channelId);
            }
            if (validChannels.Count == 0)
                return;

            long senderId = senderPlayer.PlayerData.Id;
            List<Session> recipients = [senderSession];
            HashSet<long> recipientPlayerIds = [senderId];

            lock (WorldHistoryLock)
            {
                foreach (int channelId in validChannels)
                {
                    long seq = Interlocked.Increment(ref _localWorldChatSeq);
                    string key = $"local:ch{channelId}:{senderId}:{message.CreateTime}:{seq:D16}";
                    bool stored = UpsertWorldHistoryLocked(channelId, key, true, senderId, message);
                    if (stored)
                    {
                        if (!DeliveredWorldHistoryKeys.TryGetValue(senderId, out HashSet<string>? senderDelivered))
                        {
                            senderDelivered = new HashSet<string>(StringComparer.Ordinal);
                            DeliveredWorldHistoryKeys[senderId] = senderDelivered;
                        }
                        senderDelivered.Add(key);
                        PruneDeliveredKeysLocked(senderId, senderDelivered);
                    }

                    foreach (Session other in Server.Instance.Sessions.Values)
                    {
                        if (other.player is not { } otherPlayer)
                            continue;
                        long otherId = otherPlayer.PlayerData.Id;
                        if (otherId == senderId)
                            continue;
                        if (SelectedWorldChannels.GetValueOrDefault(otherId, DefaultWorldChannelId) != channelId)
                            continue;
                        if (stored)
                        {
                            if (!DeliveredWorldHistoryKeys.TryGetValue(otherId, out HashSet<string>? otherDelivered))
                            {
                                otherDelivered = new HashSet<string>(StringComparer.Ordinal);
                                DeliveredWorldHistoryKeys[otherId] = otherDelivered;
                            }
                            if (!otherDelivered.Add(key))
                                continue;
                            PruneDeliveredKeysLocked(otherId, otherDelivered);
                        }
                        if (recipientPlayerIds.Add(otherId))
                            recipients.Add(other);
                    }
                }
            }

            foreach (Session recipient in recipients)
                recipient.SendPush(message);

            foreach (int channelId in validChannels)
                P2P.P2PBridge.PublishWorldChat(senderSession, channelId, message);
        }

        internal static List<ChatData> BuildLoginWorldChatHistory(Session session)
        {
            if (session.player is not { } player)
                return [];
            long playerId = player.PlayerData.Id;
            lock (WorldHistoryLock)
            {
                int channelId = SelectedWorldChannels.GetValueOrDefault(playerId, DefaultWorldChannelId);
                DeliveredWorldHistoryKeys.Remove(playerId);
                return TakeHistoryLocked(playerId, channelId, replayAll: false);
            }
        }

        [RequestPacketHandler("ReportBanChatRequest")]
        public static void ReportBanChatRequestHandler(Session session, Packet.Request packet)
        {
            ReportBanChatRequest? request;
            try
            {
                request = packet.Deserialize<ReportBanChatRequest>();
            }
            catch (MessagePackSerializationException)
            {
                session.SendResponse(new ReportBanChatResponse { Code = 5 }, packet.Id); // ParamsError
                return;
            }

            // Private-server policy: accept positive report counts as telemetry, never mute.
            if (request is null || request.Times <= 0)
            {
                session.SendResponse(new ReportBanChatResponse { Code = 5 }, packet.Id); // ParamsError
                return;
            }

            session.log.Info($"Repeated chat report uid={session.player.PlayerData.Id} Times={request.Times}");
            session.SendResponse(new ReportBanChatResponse { Code = 0 }, packet.Id);
        }

        [RequestPacketHandler("EnterWorldChatRequest")]
        public static void EnterWorldChatRequestHandler(Session session, Packet.Request packet)
        {
            if (session.player is null)
            {
                session.PendingEnterWorldChatRequestId = packet.Id;
                return;
            }

            SendEnterWorldChatResponse(session, packet.Id);
        }

        [RequestPacketHandler("GetWorldChannelInfoRequest")]
        public static void GetWorldChannelInfoRequestHandler(Session session, Packet.Request packet)
        {
            if (session.player is null)
            {
                session.PendingGetWorldChannelInfoRequestId = packet.Id;
                return;
            }

            SendWorldChannelInfoResponse(session, packet.Id);
        }

        public static void FlushPendingLoginChat(Session session)
        {
            if (session.PendingEnterWorldChatRequestId is int enterWorldChatRequestId)
            {
                SendEnterWorldChatResponse(session, enterWorldChatRequestId);
                session.PendingEnterWorldChatRequestId = null;
            }

            if (session.PendingGetWorldChannelInfoRequestId is int getWorldChannelInfoRequestId)
            {
                SendWorldChannelInfoResponse(session, getWorldChannelInfoRequestId);
                session.PendingGetWorldChannelInfoRequestId = null;
            }
        }

        private static void SendEnterWorldChatResponse(Session session, int packetId)
        {
            int channelId = session.player is null
                ? DefaultWorldChannelId
                : SelectedWorldChannels.GetValueOrDefault(session.player.PlayerData.Id, DefaultWorldChannelId);
            if (session.player is not null)
            {
                P2P.P2PBridge.JoinChannel(channelId);
                P2P.P2PBridge.SyncLocalProfile(session);
            }
            session.SendResponse(new EnterWorldChatResponse
            {
                Code = 0,
                ChannelId = channelId - 1
            }, packetId);
        }

        private static void SendWorldChannelInfoResponse(Session session, int packetId)
        {
            GetWorldChannelInfoResponse getWorldChannelInfoResponse = new();
            for (int channelId = MinWorldChannelId - 1; channelId <= MaxWorldChannelId - 1; channelId++)
            {
                getWorldChannelInfoResponse.ChannelInfos.Add(new()
                {
                    ChannelId = channelId,
                    PlayerNum = 0
                });
            }

            session.SendResponse(getWorldChannelInfoResponse, packetId);
        }

        [RequestPacketHandler("OfflineMessageRequest")]
        public static void OfflineMessageRequestHandler(Session session, Packet.Request packet)
        {
            OfflineMessageResponse offlineMessageResponse = new()
            {
                Code = 0,
                Messages = ChatSocialModule.OfflineMessages(session, packet.Deserialize<OfflineMessageRequest>().MessageId)
            };
            session.SendResponse(offlineMessageResponse, packet.Id);
        }
        
        [RequestPacketHandler("SendChatRequest")]
        public static void SendChatRequestHandler(Session session, Packet.Request packet)
        {
            if (ActivityChatModule.TryHandleActivitySendChat(session, packet))
                return;

            SendChatRequest request = packet.Deserialize<SendChatRequest>();
            if (request.ChatData is null || request.ChatData.MsgType == ChatMsgType.DlcRoomRecruit)
            {
                session.SendResponse(new SendChatResponse { Code = 5 }, packet.Id);
                return;
            }
            if (request.ChatData.ChannelType == ChatChannelType.Guild
                && GuildModule.FindMembership(session.player.PlayerData.Id) is null)
            {
                session.SendResponse(new SendChatResponse { Code = 20033016 }, packet.Id);
                return;
            }
            if (request.ChatData.ChannelType == ChatChannelType.Guild
                && request.ChatData.MsgType is not (ChatMsgType.Normal or ChatMsgType.Emoji or ChatMsgType.RoomMsg or ChatMsgType.DlcRoomMsg))
            {
                session.SendResponse(new SendChatResponse { Code = 5 }, packet.Id);
                return;
            }
            string? content = request.ChatData.Content?.TrimStart('\r', '\n');
            request.ChatData.Content = content;
            if (request.ChatData.MsgType == ChatMsgType.Emoji
                && (!int.TryParse(content, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int emojiId)
                    || !session.character.CanUseChatEmoji(emojiId, DateTimeOffset.UtcNow.ToUnixTimeSeconds())))
            {
                session.SendResponse(new SendChatResponse { Code = 5 }, packet.Id);
                return;
            }
            if (request.ChatData.MsgType == ChatMsgType.Gift)
            {
                int giftCode = ChatSocialModule.SendGifts(session, request.ChatData, request.TargetIdList);
                session.SendResponse(new SendChatResponse { Code = giftCode, RefreshTime = 0 }, packet.Id);
                if (giftCode == 0) session.SendPush(new NotifyWorldChat());
                return;
            }
            NotifyChatMessage notifyChatMessage = BuildNotifyChatMessage(session, request.ChatData);
            string? commandFeedback = null;
            NotifyWorldChat notifyWorldChat = new();

            if (content?.StartsWith('/') == true)
            {
                if (!PublicHostingPolicy.CanExecuteChatCommand(session.player.PlayerData.Id))
                {
                    commandFeedback = "Commands are disabled on this server.";
                }
                else
                {
                    string[] commandParts = content[1..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    string commandName = commandParts.FirstOrDefault() ?? string.Empty;

                    try
                    {
                        Command? command = CommandFactory.CreateCommand(commandName, session, commandParts[1..]);
                        if (command is null)
                        {
                            commandFeedback = $"Invalid command {commandName}, try /help";
                        }
                        else
                        {
                            command.Execute();
                            commandFeedback = "Command executed!";
                        }
                    }
                    catch (CommandMessageCallbackException ex)
                    {
                        commandFeedback = ex.Message;
                    }
                    catch (Exception ex)
                    {
#if DEBUG
                        commandFeedback = $"Command {commandName} failed to execute!, " + ex;
#else
                        commandFeedback = $"Command {commandName} failed to execute!, " + ex.Message;
#endif
                    }
                }
            }

            bool isCommand = content?.StartsWith('/') == true;
            if (isCommand)
            {
                // Keep slash commands and their feedback local-only across every chat channel.
                session.SendPush(notifyChatMessage);
            }
            else if (request.ChatData.ChannelType == ChatChannelType.Guild)
            {
                try { GuildModule.SendGuildChat(session, notifyChatMessage); }
                catch (ServerCodeException exception)
                {
                    session.SendResponse(new SendChatResponse { Code = exception.Code }, packet.Id);
                    return;
                }
                catch (Exception exception)
                {
                    session.log.Error($"Guild chat failed: {exception}");
                    session.SendResponse(new SendChatResponse { Code = 1 }, packet.Id);
                    return;
                }
            }
            else if (request.ChatData.ChannelType == ChatChannelType.Mentor)
            {
                try { MentorModule.SendMentorChat(session, notifyChatMessage); }
                catch (ServerCodeException exception)
                {
                    session.SendResponse(new SendChatResponse { Code = exception.Code }, packet.Id);
                    return;
                }
                catch (Exception exception)
                {
                    session.log.Error($"Mentor chat failed: {exception}");
                    session.SendResponse(new SendChatResponse { Code = 1 }, packet.Id);
                    return;
                }
            }
            else if (request.ChatData.ChannelType == ChatChannelType.World)
            {
                int channelId = SelectedWorldChannels.GetValueOrDefault(session.player.PlayerData.Id, DefaultWorldChannelId);
                PublishLocalWorldChat(session, channelId, notifyChatMessage);
            }
            else
            {
                session.SendPush(notifyChatMessage);
                if (request.ChatData.ChannelType == ChatChannelType.Private)
                {
                    P2P.P2PBridge.TrySendDirectChat(session, request.ChatData.TargetId, notifyChatMessage);
                }
                else if (request.ChatData.ChannelType == ChatChannelType.Room
                    && BigWorld.BigWorldP2PHub.TryGetActiveHubLevel(session, out int hubLevelId))
                {
                    P2P.P2PBridge.PublishBigWorldChat(session, hubLevelId, notifyChatMessage);
                }
            }
            session.SendResponse(new SendChatResponse { Code = 0, RefreshTime = 0 }, packet.Id);
            if (commandFeedback is not null)
                session.SendPush(BuildCommandFeedback(request.ChatData.ChannelType, commandFeedback, FreeNotice.RegionOf(session.player)));
            session.SendPush(notifyWorldChat);
        }

        internal static NotifyChatMessage BuildNotifyChatMessage(Session session, ChatData chatData)
        {
            var guild = GuildModule.FindMembership(session.player.PlayerData.Id);
            return new()
            {
                MessageId = 0,
                ChannelType = chatData.ChannelType,
                MsgType = chatData.MsgType,
                SenderId = session.player.PlayerData.Id,
                TargetId = chatData.TargetId,
                Icon = (int)session.player.PlayerData.CurrHeadPortraitId,
                HeadFrameId = (int)session.player.PlayerData.CurrHeadFrameId,
                CreateTime = DateTimeOffset.Now.ToUnixTimeSeconds(),
                NickName = P2P.P2PBridge.FormatLocalChatName(session.player.PlayerData.Name),
                NameplateId = session.character.GetCurrentWearNameplate(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                Content = chatData.Content?.TrimStart('\r', '\n') ?? (chatData.DlcRoomRecruitInfo is not null ? string.Empty : null),
                CustomContent = null,
                GiftId = chatData.GiftId,
                GiftCount = chatData.GiftCount,
                GiftStatus = chatData.GiftStatus,
                CurrMedalId = (int)session.player.PlayerData.CurrMedalId,
                BabelTowerTitleInfo = null,
                GuildRankLevel = guild is null ? 9 : GuildModule.Rank(guild, session.player.PlayerData.Id),
                GuildName = guild?.Name ?? string.Empty,
                MentorType = MentorModule.GetChatMentorType(session.player),
                CollectWordId = chatData.CollectWordId,
                ChatBoardId = (int)session.player.PlayerData.CurrentChatBoardId,
                DlcRoomRecruitInfo = chatData.DlcRoomRecruitInfo
            };
        }

        internal static NotifyChatMessage BuildCommandFeedback(ChatChannelType channelType, string content, string? region)
        {
            return new()
            {
                MessageId = 0,
                ChannelType = channelType,
                MsgType = ChatMsgType.Normal,
                SenderId = 88_001,
                Icon = 9_010_102,
                CreateTime = DateTimeOffset.Now.ToUnixTimeSeconds(),
                NickName = AscNet.GameServer.Game.ServerText.Lucia(region),
                Content = content
            };
        }

        
        [RequestPacketHandler("SelectChatChannelRequest")]
        public static void SelectChatChannelRequestHandler(Session session, Packet.Request packet)
        {
            SelectChatChannelRequest? request;
            try
            {
                request = packet.Deserialize<SelectChatChannelRequest>();
            }
            catch (MessagePackSerializationException)
            {
                session.SendResponse(new SelectChatChannelResponse { Code = 5 }, packet.Id);
                return;
            }

            if (request is null || request.ChannelId < MinWorldChannelId - 1 || request.ChannelId > MaxWorldChannelId - 1)
            {
                session.SendResponse(new SelectChatChannelResponse { Code = ChatChannelNotExist }, packet.Id);
                return;
            }
            int channelId = request.ChannelId + 1;

            List<ChatData>? history = null;
            if (session.player is { } currentPlayer)
            {
                long playerId = currentPlayer.PlayerData.Id;
                lock (WorldHistoryLock)
                {
                    int previousChannelId = SelectedWorldChannels.GetValueOrDefault(playerId, DefaultWorldChannelId);
                    bool channelChanged = previousChannelId != channelId;
                    SelectedWorldChannels[playerId] = channelId;
                    // Client shares one WorldChatList and never clears it on channel switch, so replay the
                    // target channel's history whenever switching channels to bring its messages back to bottom.
                    history = TakeHistoryLocked(playerId, channelId, replayAll: channelChanged);
                }
                P2P.P2PBridge.JoinChannel(channelId);
            }

            session.SendResponse(new SelectChatChannelResponse { Code = 0 }, packet.Id);
            if (history is { Count: > 0 })
                session.SendPush(new NotifyWorldChat { ChatMessages = history });
        }

        internal static void DeliverP2PWorldChat(int channelId, NotifyChatMessage message, string? msgId = null, bool isLocalSelf = false)
        {
            if (channelId < MinWorldChannelId
                || channelId > MaxWorldChannelId
                || IsSlashCommandMessage(message.MsgType, message.Content))
                return;
            string key = BuildP2PWorldHistoryKey(channelId, message, msgId);
            List<Session> recipients = [];
            lock (WorldHistoryLock)
            {
                UpsertWorldHistoryLocked(channelId, key, isLocalSelf, 0, message);
                if (!isLocalSelf)
                {
                    foreach (Session session in Server.Instance.Sessions.Values)
                    {
                        if (session.player is not { } player)
                            continue;
                        long playerId = player.PlayerData.Id;
                        if (SelectedWorldChannels.GetValueOrDefault(playerId, DefaultWorldChannelId) != channelId)
                            continue;
                        if (!DeliveredWorldHistoryKeys.TryGetValue(playerId, out HashSet<string>? delivered))
                        {
                            delivered = new HashSet<string>(StringComparer.Ordinal);
                            DeliveredWorldHistoryKeys[playerId] = delivered;
                        }
                        if (delivered.Add(key))
                        {
                            PruneDeliveredKeysLocked(playerId, delivered);
                            recipients.Add(session);
                        }
                    }
                }
            }

            foreach (Session session in recipients)
                session.SendPush(message);
        }

        internal static void IngestP2PWorldChatHistory(
            int channelId,
            IReadOnlyList<(string MsgId, bool IsLocalSelf, NotifyChatMessage Message)> items)
        {
            if (channelId < MinWorldChannelId || channelId > MaxWorldChannelId || items.Count == 0)
                return;
            List<(Session Session, List<ChatData> Unseen)> deliveries = [];
            lock (WorldHistoryLock)
            {
                bool anyAdded = false;
                foreach ((string msgId, bool isLocalSelf, NotifyChatMessage message) in items)
                {
                    if (IsSlashCommandMessage(message.MsgType, message.Content))
                        continue;
                    string key = BuildP2PWorldHistoryKey(channelId, message, msgId);
                    if (UpsertWorldHistoryLocked(channelId, key, isLocalSelf, 0, message))
                        anyAdded = true;
                }
                if (!anyAdded)
                    return;
                foreach (Session session in Server.Instance.Sessions.Values)
                {
                    if (session.player is not { } player)
                        continue;
                    long playerId = player.PlayerData.Id;
                    if (SelectedWorldChannels.GetValueOrDefault(playerId, DefaultWorldChannelId) != channelId)
                        continue;
                    List<ChatData> unseen = TakeHistoryLocked(playerId, channelId, replayAll: false);
                    if (unseen.Count > 0)
                        deliveries.Add((session, unseen));
                }
            }
            foreach ((Session session, List<ChatData> unseen) in deliveries)
                session.SendPush(new NotifyWorldChat { ChatMessages = unseen });
        }

        internal static bool HandleP2PDirectChat(NotifyChatMessage message)
        {
            uint sender = (uint)message.SenderId;
            bool inspected = false;
            List<Session> eligible = [];
            List<Session> matched = [];
            foreach (Session session in Server.Instance.Sessions.Values)
            {
                inspected |= session.TryExecuteLocked(() =>
                {
                    var social = session.player.Social;
                    if (social.Blocked.ContainsKey(sender)) return;
                    eligible.Add(session);
                    if (social.Friends.ContainsKey(sender) || social.Applications.ContainsKey(sender))
                        matched.Add(session);
                });
            }
            List<Session> recipients = matched.Count > 0 ? matched : (eligible.Count == 1 ? eligible : []);
            if (recipients.Count == 0) return inspected;

            bool delivered = false;
            foreach (Session session in recipients)
            {
                delivered |= session.TryExecuteLocked(() =>
                {
                    if (session.player.Social.Blocked.ContainsKey(sender)) return;
                    NotifyChatMessage copy = new()
                    {
                        MessageId = message.MessageId,
                        ChannelType = ChatChannelType.Private,
                        MsgType = message.MsgType,
                        SenderId = message.SenderId,
                        TargetId = session.player.PlayerData.Id,
                        Icon = message.Icon,
                        HeadFrameId = message.HeadFrameId,
                        CreateTime = message.CreateTime,
                        NickName = message.NickName,
                        NameplateId = message.NameplateId,
                        Content = message.Content,
                        CurrMedalId = message.CurrMedalId,
                        GuildRankLevel = message.GuildRankLevel,
                        GuildName = message.GuildName,
                        ChatBoardId = message.ChatBoardId
                    };
                    session.SendPush(copy);
                });
            }
            return delivered;
        }

        public static ChatData MakeLuciaMessage(string content, string? region = null)
        {
            return new ChatData()
            {
                MessageId = 1,
                Content = content,
                Icon = 9010102,
                ChannelType = ChatChannelType.World,
                MsgType = ChatMsgType.Normal,
                SenderId = 0,
                NickName = AscNet.GameServer.Game.ServerText.Lucia(region),
                CreateTime = DateTimeOffset.Now.ToUnixTimeSeconds()
            };
        }

        public static ChatData MakeLuciaWorldMessage(string content, string? region = null)
        {
            ChatData message = MakeLuciaMessage(content, region);
            message.SenderId = 88001;
            return message;
        }

        #region EmojiPackModule
        [RequestPacketHandler("GetEmojiPackageIdRequest")]
        public static void GetEmojiPackageIdRequestHandler(Session session, Packet.Request packet)
        {
            session.SendResponse(new GetEmojiPackageIdResponse()
            {
                Code = 0,
                OrderEmojiPackageIds = ChatSocialModule.EmojiPackOrder(session)
            }, packet.Id);
        }
        #endregion
    }
}
