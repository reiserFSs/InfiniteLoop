using System.Collections.Concurrent;
using System.Globalization;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.chat;
using MessagePack;

namespace AscNet.GameServer.Handlers
{
    public static class ActivityChatModule
    {
        public const int ActivityChannelType = 9;

        private const int SuccessCode = 0;
        private const int ParamsErrorCode = 5;
        // Authentic 7.0 CodeText.json codes for Activity Chat (20033020..20033022).
        private const int ChatActivityChannelNotExist = 20033020;
        private const int ChatActivityChannelNotJoined = 20033021;
        private const int ChatActivityChannelGroupMismatch = 20033022;

        private static readonly object Sync = new();
        private static readonly Lazy<List<ChatActivityChannelTable>> Channels = new(() =>
            TableReaderV2.Parse<ChatActivityChannelTable>().ToList());

        // playerId -> (session, groupId -> channelId)
        private static readonly Dictionary<long, (Session Session, Dictionary<int, string> Groups)> PlayerSubscriptions = new();
        // channelId -> set of subscribed playerIds
        private static readonly Dictionary<string, HashSet<long>> ChannelSubscribers = new(StringComparer.Ordinal);
        // server-authoritative closed channels
        private static readonly HashSet<string> ClosedChannels = new(StringComparer.Ordinal);
        private static int NextMessageId;

        [RequestPacketHandler("JoinActivityChatChannelRequest")]
        public static void JoinActivityChatChannelRequestHandler(Session session, Packet.Request packet)
        {
            JoinActivityChatChannelRequest? request = TryDeserialize<JoinActivityChatChannelRequest>(packet);
            if (request is null || request.GroupId <= 0 || session.player is null)
            {
                session.SendResponse(new JoinActivityChatChannelResponse { Code = ParamsErrorCode }, packet.Id);
                return;
            }

            List<ChatActivityChannelTable> groupChannels = Channels.Value
                .Where(c => c.GroupId == request.GroupId)
                .ToList();
            if (groupChannels.Count == 0)
            {
                session.SendResponse(new JoinActivityChatChannelResponse { Code = ChatActivityChannelGroupMismatch }, packet.Id);
                return;
            }

            string? chosenChannelId = null;
            int errorCode = SuccessCode;
            lock (Sync)
            {
                if (string.IsNullOrWhiteSpace(request.ChannelId))
                {
                    ChatActivityChannelTable? firstOpen = groupChannels.FirstOrDefault(c =>
                        !string.IsNullOrEmpty(c.Id) && !ClosedChannels.Contains(c.Id));
                    chosenChannelId = firstOpen?.Id;
                    if (string.IsNullOrEmpty(chosenChannelId))
                        errorCode = ChatActivityChannelNotExist;
                }
                else
                {
                    ChatActivityChannelTable? match = groupChannels.FirstOrDefault(c =>
                        string.Equals(c.Id, request.ChannelId, StringComparison.Ordinal));
                    if (match is not null)
                    {
                        if (!ClosedChannels.Contains(match.Id))
                            chosenChannelId = match.Id;
                        else
                            errorCode = ChatActivityChannelNotExist;
                    }
                    else if (Channels.Value.Any(c => string.Equals(c.Id, request.ChannelId, StringComparison.Ordinal)))
                    {
                        errorCode = ChatActivityChannelGroupMismatch;
                    }
                    else
                    {
                        errorCode = ChatActivityChannelNotExist;
                    }
                }

                if (errorCode == SuccessCode && !string.IsNullOrEmpty(chosenChannelId))
                {
                    long playerId = session.player.PlayerData.Id;
                    if (!PlayerSubscriptions.TryGetValue(playerId, out (Session Session, Dictionary<int, string> Groups) entry))
                    {
                        entry = (session, new Dictionary<int, string>());
                        PlayerSubscriptions[playerId] = entry;
                    }
                    else
                    {
                        entry.Session = session;
                        PlayerSubscriptions[playerId] = entry;
                    }

                    if (entry.Groups.TryGetValue(request.GroupId, out string? previousChannel)
                        && !string.Equals(previousChannel, chosenChannelId, StringComparison.Ordinal))
                    {
                        RemovePlayerFromChannelLocked(playerId, previousChannel);
                    }

                    entry.Groups[request.GroupId] = chosenChannelId;
                    if (!ChannelSubscribers.TryGetValue(chosenChannelId, out HashSet<long>? subscribers))
                    {
                        subscribers = new HashSet<long>();
                        ChannelSubscribers[chosenChannelId] = subscribers;
                    }
                    subscribers.Add(playerId);
                }
            }

            if (errorCode != SuccessCode || string.IsNullOrEmpty(chosenChannelId))
            {
                session.SendResponse(new JoinActivityChatChannelResponse { Code = errorCode == SuccessCode ? ChatActivityChannelNotExist : errorCode }, packet.Id);
                return;
            }

            session.SendResponse(new JoinActivityChatChannelResponse
            {
                Code = SuccessCode,
                ChannelId = chosenChannelId
            }, packet.Id);
        }

        [RequestPacketHandler("LeaveActivityChatChannelRequest")]
        public static void LeaveActivityChatChannelRequestHandler(Session session, Packet.Request packet)
        {
            LeaveActivityChatChannelRequest? request = TryDeserialize<LeaveActivityChatChannelRequest>(packet);
            if (request is null || session.player is null)
            {
                session.SendResponse(new LeaveActivityChatChannelResponse { Code = ParamsErrorCode }, packet.Id);
                return;
            }

            if (!string.IsNullOrWhiteSpace(request.ChannelId))
            {
                long playerId = session.player.PlayerData.Id;
                lock (Sync)
                {
                    RemovePlayerFromChannelLocked(playerId, request.ChannelId);
                    if (PlayerSubscriptions.TryGetValue(playerId, out (Session Session, Dictionary<int, string> Groups) entry))
                    {
                        List<int> groupsToRemove = entry.Groups
                            .Where(kv => string.Equals(kv.Value, request.ChannelId, StringComparison.Ordinal))
                            .Select(kv => kv.Key)
                            .ToList();
                        foreach (int g in groupsToRemove)
                            entry.Groups.Remove(g);
                        if (entry.Groups.Count == 0)
                            PlayerSubscriptions.Remove(playerId);
                    }
                }
            }

            session.SendResponse(new LeaveActivityChatChannelResponse { Code = SuccessCode }, packet.Id);
        }

        // Integration hook for ChatModule.SendChatRequestHandler:
        //   if (ActivityChatModule.TryHandleActivitySendChat(session, packet)) return;
        public static bool TryHandleActivitySendChat(Session session, Packet.Request packet)
        {
            ActivitySendChatRequest? request = TryDeserialize<ActivitySendChatRequest>(packet);
            if (request?.ChatData is null || request.ChatData.ChannelType != ActivityChannelType)
                return false;

            if (session.player is null)
            {
                SendActivityChatResponse(session, new ActivitySendChatResponse { Code = ParamsErrorCode }, packet.Id);
                return true;
            }

            int msgType = request.ChatData.MsgType;
            if (msgType is not ((int)ChatMsgType.Normal or (int)ChatMsgType.Emoji))
            {
                SendActivityChatResponse(session, new ActivitySendChatResponse { Code = ParamsErrorCode }, packet.Id);
                return true;
            }

            string? content = request.ChatData.Content?.TrimStart('\r', '\n');
            if (string.IsNullOrEmpty(content))
            {
                SendActivityChatResponse(session, new ActivitySendChatResponse { Code = ParamsErrorCode }, packet.Id);
                return true;
            }

            if (msgType == (int)ChatMsgType.Emoji
                && (!int.TryParse(content, NumberStyles.None, CultureInfo.InvariantCulture, out int emojiId)
                    || !session.character.CanUseChatEmoji(emojiId, DateTimeOffset.UtcNow.ToUnixTimeSeconds())))
            {
                SendActivityChatResponse(session, new ActivitySendChatResponse { Code = ParamsErrorCode }, packet.Id);
                return true;
            }

            long senderId = session.player.PlayerData.Id;
            string? targetChannelId = request.ChatData.ChannelId;
            List<Session>? recipients = null;
            int errorCode = SuccessCode;

            lock (Sync)
            {
                if (string.IsNullOrWhiteSpace(targetChannelId)
                    && PlayerSubscriptions.TryGetValue(senderId, out (Session Session, Dictionary<int, string> Groups) sub))
                {
                    targetChannelId = sub.Groups.Values.FirstOrDefault();
                }

                bool channelDefined = !string.IsNullOrWhiteSpace(targetChannelId)
                    && Channels.Value.Any(c => string.Equals(c.Id, targetChannelId, StringComparison.Ordinal));
                if (!channelDefined || ClosedChannels.Contains(targetChannelId!))
                {
                    errorCode = ChatActivityChannelNotExist;
                }
                else if (!ChannelSubscribers.TryGetValue(targetChannelId!, out HashSet<long>? subscriberIds)
                    || !subscriberIds.Contains(senderId))
                {
                    errorCode = ChatActivityChannelNotJoined;
                }
                else
                {
                    // Refresh sender session handle in case of reconnect.
                    if (PlayerSubscriptions.TryGetValue(senderId, out (Session Session, Dictionary<int, string> Groups) existing))
                    {
                        existing.Session = session;
                        PlayerSubscriptions[senderId] = existing;
                    }

                    recipients = new List<Session>(subscriberIds.Count);
                    foreach (long memberId in subscriberIds)
                    {
                        if (PlayerSubscriptions.TryGetValue(memberId, out (Session Session, Dictionary<int, string> Groups) member))
                            recipients.Add(member.Session);
                    }
                }
            }

            if (errorCode != SuccessCode || recipients is null)
            {
                SendActivityChatResponse(session, new ActivitySendChatResponse { Code = errorCode == SuccessCode ? ChatActivityChannelNotExist : errorCode }, packet.Id);
                return true;
            }

            Guild? guild = GuildModule.FindMembership(senderId);
            long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ActivityChatData outgoing = new()
            {
                MessageId = Interlocked.Increment(ref NextMessageId),
                ChannelType = ActivityChannelType,
                MsgType = msgType,
                SenderId = senderId,
                Icon = (int)session.player.PlayerData.CurrHeadPortraitId,
                HeadFrameId = (int)session.player.PlayerData.CurrHeadFrameId,
                NickName = session.player.PlayerData.Name ?? string.Empty,
                TargetId = request.ChatData.TargetId,
                CreateTime = nowSec,
                Content = content,
                CustomContent = null,
                GiftId = 0,
                GiftCount = 0,
                GiftStatus = 0,
                IsRead = false,
                CurrMedalId = (int)session.player.PlayerData.CurrMedalId,
                BabelTowerTitleInfo = null,
                GuildRankLevel = guild is null ? 9 : GuildModule.Rank(guild, senderId),
                GuildName = guild?.Name ?? string.Empty,
                MentorType = MentorModule.GetChatMentorType(session.player),
                CollectWordId = request.ChatData.CollectWordId,
                NameplateId = session.character.GetCurrentWearNameplate(nowSec),
                ChatBoardId = (int)session.player.PlayerData.CurrentChatBoardId,
                ChannelId = targetChannelId,
                RaceTitle = RaceModule.BuildPlayerRaceTitleSnapshot(senderId)
            };

            NotifyActivityChat push = new()
            {
                ChannelId = targetChannelId!,
                ChatMessages = [outgoing]
            };

            foreach (Session recipient in recipients)
                recipient.SendPush(push);

            SendActivityChatResponse(session, new ActivitySendChatResponse
            {
                Code = SuccessCode,
                RefreshTime = 0,
                ChatData = outgoing
            }, packet.Id);

            return true;
        }

        // Closes an activity chat channel and notifies all subscribed sessions.
        public static void CloseChannel(string channelId)
        {
            if (string.IsNullOrWhiteSpace(channelId))
                return;

            List<Session> affected = new();
            lock (Sync)
            {
                ClosedChannels.Add(channelId);
                if (ChannelSubscribers.Remove(channelId, out HashSet<long>? subscribers))
                {
                    foreach (long playerId in subscribers)
                    {
                        if (!PlayerSubscriptions.TryGetValue(playerId, out (Session Session, Dictionary<int, string> Groups) entry))
                            continue;
                        affected.Add(entry.Session);
                        List<int> groupsToRemove = entry.Groups
                            .Where(kv => string.Equals(kv.Value, channelId, StringComparison.Ordinal))
                            .Select(kv => kv.Key)
                            .ToList();
                        foreach (int g in groupsToRemove)
                            entry.Groups.Remove(g);
                        if (entry.Groups.Count == 0)
                            PlayerSubscriptions.Remove(playerId);
                    }
                }
            }

            NotifyActivityChatChannelClose closePush = new() { ChannelId = channelId };
            foreach (Session session in affected)
                session.SendPush(closePush);
        }

        public static void ClearSessionSubscriptions(long playerId)
        {
            lock (Sync)
            {
                if (!PlayerSubscriptions.Remove(playerId, out (Session Session, Dictionary<int, string> Groups) entry))
                    return;
                foreach (string channelId in entry.Groups.Values)
                    RemovePlayerFromChannelLocked(playerId, channelId);
            }
        }

        public static string? GetSubscribedChannelId(long playerId, int groupId)
        {
            lock (Sync)
            {
                return PlayerSubscriptions.TryGetValue(playerId, out (Session Session, Dictionary<int, string> Groups) entry)
                    && entry.Groups.TryGetValue(groupId, out string? channelId)
                    ? channelId
                    : null;
            }
        }

        internal static void ResetForTests()
        {
            lock (Sync)
            {
                PlayerSubscriptions.Clear();
                ChannelSubscribers.Clear();
                ClosedChannels.Clear();
            }
        }

        private static void RemovePlayerFromChannelLocked(long playerId, string channelId)
        {
            if (ChannelSubscribers.TryGetValue(channelId, out HashSet<long>? subscribers))
            {
                subscribers.Remove(playerId);
                if (subscribers.Count == 0)
                    ChannelSubscribers.Remove(channelId);
            }
        }

        private static void SendActivityChatResponse(Session session, ActivitySendChatResponse response, int packetId)
        {
            byte[] payload = MessagePackSerializer.Serialize(response);
            session.SendResponse("SendChatResponse", payload, packetId);
        }

        private static T? TryDeserialize<T>(Packet.Request packet) where T : class
        {
            try
            {
                return packet.Deserialize<T>();
            }
            catch (MessagePackSerializationException)
            {
                return null;
            }
        }
    }
}
