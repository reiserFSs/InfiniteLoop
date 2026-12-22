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
        private const int DefaultWorldChannelId = 1;
        private const int MinWorldChannelId = 1;
        private const int MaxWorldChannelId = 7;
        private const int ChatChannelNotExist = 20033013;
        private static readonly ConcurrentDictionary<long, int> SelectedWorldChannels = new();

        internal static void ClearChannelSelection(long playerId) => SelectedWorldChannels.TryRemove(playerId, out _);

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
                ChannelId = channelId
            }, packetId);
        }

        private static void SendWorldChannelInfoResponse(Session session, int packetId)
        {
            GetWorldChannelInfoResponse getWorldChannelInfoResponse = new();
            for (int channelId = 0; channelId <= 7; channelId++)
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
            if (request.ChatData is null)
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

            if (request.ChatData.ChannelType == ChatChannelType.Guild)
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
            else
            {
                session.SendPush(notifyChatMessage);
                if (content?.StartsWith('/') != true)
                {
                    if (request.ChatData.ChannelType == ChatChannelType.World)
                    {
                        int channelId = SelectedWorldChannels.GetValueOrDefault(session.player.PlayerData.Id, DefaultWorldChannelId);
                        P2P.P2PBridge.PublishWorldChat(session, channelId, notifyChatMessage);
                    }
                    else if (request.ChatData.ChannelType == ChatChannelType.Private)
                    {
                        P2P.P2PBridge.TrySendDirectChat(session, request.ChatData.TargetId, notifyChatMessage);
                    }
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
                Content = chatData.Content?.TrimStart('\r', '\n'),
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
                ChatBoardId = (int)session.player.PlayerData.CurrentChatBoardId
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

            if (request is null || request.ChannelId < MinWorldChannelId || request.ChannelId > MaxWorldChannelId)
            {
                session.SendResponse(new SelectChatChannelResponse { Code = ChatChannelNotExist }, packet.Id);
                return;
            }

            if (session.player is not null)
            {
                SelectedWorldChannels[session.player.PlayerData.Id] = request.ChannelId;
                P2P.P2PBridge.JoinChannel(request.ChannelId);
            }

            session.SendResponse(new SelectChatChannelResponse { Code = 0 }, packet.Id);
        }

        internal static void DeliverP2PWorldChat(int channelId, NotifyChatMessage message)
        {
            foreach (Session session in Server.Instance.Sessions.Values)
            {
                if (session.player is null)
                    continue;
                int selected = SelectedWorldChannels.GetValueOrDefault(session.player.PlayerData.Id, DefaultWorldChannelId);
                if (selected == channelId)
                    session.SendPush(message);
            }
        }

        internal static void DeliverP2PDirectChat(NotifyChatMessage message)
        {
            List<Session> active = Server.Instance.Sessions.Values
                .Where(s => s.player is not null && !s.player.Social.Blocked.ContainsKey((uint)message.SenderId))
                .ToList();
            List<Session> matched = active
                .Where(s => s.player!.Social.Friends.ContainsKey((uint)message.SenderId)
                    || s.player.Social.Applications.ContainsKey((uint)message.SenderId))
                .ToList();
            List<Session> recipients = matched.Count > 0 ? matched : (active.Count == 1 ? active : []);
            foreach (Session session in recipients)
            {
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
            }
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
