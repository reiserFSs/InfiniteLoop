using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.config;
using AscNet.Table.V2.share.player;
using MongoDB.Driver;

namespace AscNet.GameServer.Handlers;

internal static class SocialModule
{
    // ponytail: session dispatch already serializes social mutations with GuildModule.MembershipLock;
    // move to ordered per-player locks if the server removes that global dispatch lock.
    private static readonly Lazy<Dictionary<string, string>> Settings = new(() => TableReaderV2.Parse<ConfigTable>().ToDictionary(r => r.Key, r => r.Value));
    private static readonly Lazy<int> RemarkLimit = new(() => TableReaderV2.Parse<AscNet.Table.V2.client.config.ClientConfigTable>().Single(r => r.Key == "MaxNameLength").Value);
    private static int Setting(string key) => int.Parse(Settings.Value[key]);
    private static uint Now => checked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    private static uint Id(Player p) => checked((uint)p.PlayerData.Id);
    private sealed class SocialFailure(int code) : Exception { public int Code { get; } = code; }
    private static void Require(bool valid, int code) { if (!valid) throw new SocialFailure(code); }
    private static Player? TryLocalTarget(Session session, uint id)
    {
        Require(id != Id(session.player), 20031008);
        if (P2P.P2PBridge.IsSyntheticPeerUid(id)) return null;
        return Server.Instance.SessionFromUID(id)?.player ?? Player.TryFromPlayerId(id);
    }
    private static Player Target(Session session, uint id) =>
        TryLocalTarget(session, id) ?? throw new SocialFailure(20031013);
    private static int Capacity(Player p) => SessionExtensions.GetMaxFriendCount(p);
    private static void Allowed(Player a, Player b) => Require(!a.Social.Blocked.ContainsKey(Id(b)) && !b.Social.Blocked.ContainsKey(Id(a)), 20031024);
    private static void Push<T>(uint id, T message) where T : new()
    {
        Session? target = Server.Instance.SessionFromUID(id);
        if (target is not null) target.SendPush(message);
    }
    private static int Execute(Action action)
    {
        try { lock (GuildModule.MembershipLock) action(); return 0; }
        catch (SocialFailure failure) { return failure.Code; }
    }
    internal static NotifySocialData BuildLoginData(Player p) => new()
    {
        FriendData = p.Social.Friends.Select(r => new NotifySocialData.NotifySocialDataFriendData { PlayerId = r.Key, CreateTime = r.Value }).ToList(),
        ApplyData = p.Social.Applications.Select(r => new NotifySocialData.NotifySocialDataFriendData { PlayerId = r.Key, CreateTime = r.Value }).ToList(),
        Remarks = p.Social.Remarks.Select(r => new SocialRemark { Id = r.Key, Remark = r.Value }).ToList(),
        BlockData = p.Social.Blocked.Select(r => new SocialBlock { PlayerId = r.Key, BlockTime = r.Value }).ToList()
    };

    [RequestPacketHandler("ApplyFriendRequest")]
    public static void ApplyFriend(Session session, Packet.Request packet)
    {
        var request = packet.Deserialize<ApplyFriendRequest>();
        ApplyFriendResponse response = new();
        response.Code = Execute(() =>
        {
            Player a = session.player;
            uint aid = Id(a), bid = request.TargetPlayerId, now = Now;
            Player? localTarget = TryLocalTarget(session, bid);
            if (localTarget is null && P2P.P2PBridge.IsKnownPeerUid(bid))
            {
                Require(!a.Social.Blocked.ContainsKey(bid), 20031024);
                Require(!a.Social.Friends.ContainsKey(bid), 20031003);
                if (a.Social.Deleted.TryGetValue(bid, out uint deletedRemote) && (long)deletedRemote + Setting("FriendDeleteApplyIntervalSecond") > now)
                { response.OperationTime = deletedRemote; throw new SocialFailure(20031002); }
                Require(a.Social.Friends.Count < Capacity(a), 20031015);
                long remoteDay = now / 86400;
                if (a.Social.ApplicationDay != remoteDay) { a.Social.ApplicationDay = remoteDay; a.Social.DailyApplications = 0; }
                Require(a.Social.DailyApplications < Setting("ApplyFriendDailyLimit"), 20031030);
                a.Social.DailyApplications++;
                a.SaveChecked();
                response.OperationTime = now;
                P2P.P2PBridge.SendFriendApply(a.PlayerData.Id, bid);
                return;
            }

            Player b = localTarget ?? throw new SocialFailure(20031013);
            Allowed(a, b);
            Require(!a.Social.Friends.ContainsKey(bid), 20031003);
            if (b.Social.Refused.TryGetValue(aid, out uint refused) && (long)refused + Setting("FriendRefuseApplyIntervalSecond") > now)
            { response.OperationTime = refused; throw new SocialFailure(20031001); }
            if (a.Social.Deleted.TryGetValue(bid, out uint deleted) && (long)deleted + Setting("FriendDeleteApplyIntervalSecond") > now)
            { response.OperationTime = deleted; throw new SocialFailure(20031002); }
            Require(!b.Social.Applications.TryGetValue(aid, out uint applied) || (long)applied + Setting("FriendApplyIntervalHour") * 3600L <= now, 20031004);
            Require(a.Social.Friends.Count < Capacity(a), 20031015);
            Require(b.Social.Friends.Count < Capacity(b), 20031016);
            Require(b.Social.Applications.ContainsKey(aid) || b.Social.Applications.Count < Setting("FriendMaxAcceptApplyCount"), 20031017);
            long day = now / 86400;
            if (a.Social.ApplicationDay != day) { a.Social.ApplicationDay = day; a.Social.DailyApplications = 0; }
            Require(a.Social.DailyApplications < Setting("ApplyFriendDailyLimit"), 20031030);
            a.Social.DailyApplications++;
            b.Social.Applications[aid] = now;
            b.SaveChecked(); a.SaveChecked();
            response.OperationTime = now;
            Push(bid, new NotifyAddApply { ApplyId = aid, CreateTime = now });
        });
        if (response.Code == 0) response.Code = 20031011;
        session.SendResponse(response, packet.Id);
    }

    [RequestPacketHandler("OperationApplyFriendRequest")]
    public static void Operate(Session session, Packet.Request packet)
    {
        var request = packet.Deserialize<OperationApplyFriendRequest>();
        var response = new OperationApplyFriendResponse();
        response.Code = Execute(() =>
        {
            Player a = session.player;
            uint aid = Id(a), bid = request.TargetPlayerId, now = Now;
            Player? localTarget = TryLocalTarget(session, bid);
            if (localTarget is null && (P2P.P2PBridge.IsKnownPeerUid(bid) || P2P.P2PBridge.IsSyntheticPeerUid(bid)))
            {
                Require(a.Social.Applications.ContainsKey(bid), 20031005);
                if (request.IsAccept)
                {
                    Require(!a.Social.Blocked.ContainsKey(bid), 20031024);
                    Require(!a.Social.Friends.ContainsKey(bid), 20031020);
                    Require(a.Social.Friends.Count < Capacity(a), 20031006);
                    a.Social.Friends[bid] = now;
                }
                else a.Social.Refused[bid] = now;
                a.Social.Applications.Remove(bid);
                a.SaveChecked();
                if (request.IsAccept) P2P.P2PBridge.SendFriendAccept(bid);
                else P2P.P2PBridge.SendFriendRefuse(bid);
                return;
            }

            Player b = localTarget ?? throw new SocialFailure(20031013);
            Require(a.Social.Applications.ContainsKey(bid), 20031005);
            if (request.IsAccept)
            {
                Allowed(a, b);
                Require(!a.Social.Friends.ContainsKey(bid), 20031020);
                Require(a.Social.Friends.Count < Capacity(a), 20031006);
                Require(b.Social.Friends.Count < Capacity(b), 20031014);
                a.Social.Friends[bid] = now; b.Social.Friends[aid] = now;
                b.Social.Applications.Remove(aid);
            }
            else a.Social.Refused[bid] = now;
            a.Social.Applications.Remove(bid);
            b.SaveChecked(); a.SaveChecked();
            if (request.IsAccept) Push(bid, new NotifyAddFriend { PlayerId = aid, CreateTime = now });
            else Push(bid, new NotifyRefuseApply());
        });
        session.SendResponse(response, packet.Id);
    }

    private static void RemovePair(Player a, Player b)
    {
        uint aid = Id(a), bid = Id(b);
        a.Social.Friends.Remove(bid); b.Social.Friends.Remove(aid);
        a.Social.Remarks.Remove(bid); b.Social.Remarks.Remove(aid);
        a.Social.Applications.Remove(bid); b.Social.Applications.Remove(aid);
    }
    [RequestPacketHandler("DeleteFriendRequest")]
    public static void Delete(Session session, Packet.Request packet)
    {
        var request = packet.Deserialize<DeleteFriendRequest>();
        var response = new DeleteFriendResponse();
        response.Code = Execute(() =>
        {
            Require(request.Ids is { Count: > 0 }, 20031010);
            Player a = session.player;
            uint selfId = Id(a);
            List<uint> distinctIds = request.Ids!.Distinct().ToList();
            Dictionary<uint, Player> resolved = new(distinctIds.Count);
            List<long> offlineIds = [];
            foreach (uint id in distinctIds)
            {
                if (id == selfId || P2P.P2PBridge.IsSyntheticPeerUid(id)) continue;
                if (Server.Instance.SessionFromUID(id)?.player is { } online) resolved[id] = online;
                else offlineIds.Add(id);
            }
            if (offlineIds.Count > 0)
            {
                foreach (Player player in Player.collection.Find(Builders<Player>.Filter.In(p => p.PlayerData.Id, offlineIds)).ToList())
                    resolved.TryAdd(Id(player), player);
            }
            List<Player> targets = new(distinctIds.Count);
            List<uint> remoteDeletes = [];
            foreach (uint id in distinctIds)
            {
                Require(id != selfId, 20031008);
                if (resolved.TryGetValue(id, out Player? local))
                    targets.Add(local);
                else if (P2P.P2PBridge.IsKnownPeerUid(id) || P2P.P2PBridge.IsSyntheticPeerUid(id))
                    remoteDeletes.Add(id);
                else
                    throw new SocialFailure(20031013);
            }
            Require(targets.All(b => a.Social.Friends.ContainsKey(Id(b))) && remoteDeletes.All(a.Social.Friends.ContainsKey), 20031021);
            foreach (Player b in targets)
            {
                RemovePair(a, b); a.Social.Deleted[Id(b)] = Now;
                b.SaveChecked();
            }
            foreach (uint rid in remoteDeletes)
            {
                a.Social.Friends.Remove(rid);
                a.Social.Remarks.Remove(rid);
                a.Social.Applications.Remove(rid);
                a.Social.Deleted[rid] = Now;
            }
            a.SaveChecked();
            foreach (Player b in targets) Push(Id(b), new NotifyDeleteFriend { PlayerId = Id(a) });
            foreach (uint rid in remoteDeletes) P2P.P2PBridge.SendFriendDelete(rid);
        });
        if (response.Code == 0) response.Code = 20031012;
        session.SendResponse(response, packet.Id);
    }
    [RequestPacketHandler("FriendRemarkRequest")]
    public static void Remark(Session session, Packet.Request packet)
    {
        var request = packet.Deserialize<FriendRemarkRequest>();
        var response = new FriendRemarkResponse { Code = Execute(() =>
        {
            if (TryLocalTarget(session, request.Id) is null && !P2P.P2PBridge.IsKnownPeerUid(request.Id) && !P2P.P2PBridge.IsSyntheticPeerUid(request.Id))
                throw new SocialFailure(20031013);
            Require(session.player.Social.Friends.ContainsKey(request.Id), 20031021);
            Require(request.Name is not null && request.Name.EnumerateRunes().Count() <= RemarkLimit.Value && !request.Name.Any(char.IsControl), 20031022);
            if (request.Name!.Length == 0) session.player.Social.Remarks.Remove(request.Id);
            else session.player.Social.Remarks[request.Id] = request.Name;
            session.player.SaveChecked();
        }) };
        session.SendResponse(response, packet.Id);
    }
    [RequestPacketHandler("BlockPlayerRequest")]
    public static void Block(Session session, Packet.Request packet)
    {
        var request = packet.Deserialize<BlockPlayerRequest>();
        var response = new BlockPlayerResponse { Code = Execute(() =>
        {
            Player a = session.player;
            if (P2P.P2PBridge.IsSyntheticPeerUid(request.PlayerId))
            {
                Require(!a.Social.Blocked.ContainsKey(request.PlayerId), 20031025);
                Require(a.Social.Blocked.Count < Setting("FriendMaxBlacklistCount"), 20031026);
                a.Social.Friends.Remove(request.PlayerId);
                a.Social.Remarks.Remove(request.PlayerId);
                a.Social.Applications.Remove(request.PlayerId);
                a.Social.Blocked[request.PlayerId] = Now;
                a.SaveChecked();
                P2P.P2PBridge.SendFriendDelete(request.PlayerId);
                return;
            }
            Player b = Target(session, request.PlayerId);
            Require(!a.Social.Blocked.ContainsKey(Id(b)), 20031025);
            Require(a.Social.Blocked.Count < Setting("FriendMaxBlacklistCount"), 20031026);
            RemovePair(a, b); a.Social.Blocked[Id(b)] = Now;
            b.SaveChecked(); a.SaveChecked();
            Push(Id(b), new NotifyBlock { PlayerId = Id(a) });
        }) };
        session.SendResponse(response, packet.Id);
    }
    [RequestPacketHandler("RemoveBlacklistRequest")]
    public static void Unblock(Session session, Packet.Request packet)
    {
        var request = packet.Deserialize<RemoveBlacklistRequest>();
        var response = new RemoveBlacklistResponse { Code = Execute(() =>
        {
            if (!P2P.P2PBridge.IsSyntheticPeerUid(request.PlayerId))
                _ = Target(session, request.PlayerId);
            Require(session.player.Social.Blocked.Remove(request.PlayerId), 20031028);
            session.player.SaveChecked();
        }) };
        session.SendResponse(response, packet.Id);
    }
    [RequestPacketHandler("GetSpecifyPlayerInfoRequest")]
    public static void Specify(Session session, Packet.Request packet)
    {
        var request = packet.Deserialize<GetSpecifyPlayerInfoRequest>();
        var response = new GetSpecifyPlayerInfoResponse();
        response.Code = Execute(() =>
        {
            if (P2P.P2PBridge.IsSyntheticPeerUid(request.Id))
            {
                if (P2P.P2PBridge.TryGetRemotePlayerInfo(request.Id, out var remoteOnly))
                {
                    response.PlayerInfo = remoteOnly;
                    return;
                }
                throw new SocialFailure(20031013);
            }
            Player? p = request.Id == Id(session.player) ? session.player : Server.Instance.SessionFromUID(request.Id)?.player ?? Player.TryFromPlayerId(request.Id);
            if (p is not null)
                response.PlayerInfo = PlayerModule.ToPlayerInfo(p);
            else if (P2P.P2PBridge.TryGetRemotePlayerInfo(request.Id, out var remoteInfo))
                response.PlayerInfo = remoteInfo;
            else
                throw new SocialFailure(20031013);
        });
        session.SendResponse(response, packet.Id);
    }
    [RequestPacketHandler("GetRecommendPlayerListRequest")]
    public static void Recommend(Session session, Packet.Request packet)
    {
        var response = new GetRecommendPlayerListResponse();
        response.Code = Execute(() =>
        {
            Player a = session.player; uint now = Now;
            Require(a.Social.RecommendTime == 0 || (long)a.Social.RecommendTime + Setting("FriendRecommendIntervalTime") <= now, 20031007);
            int maxRecommend = Setting("FriendMaxRecommendCount");
            // AscNet policy: surface live P2P peers first, then fill remaining slots with recent local accounts.
            List<GetPlayerInfoListResponse.GetPlayerInfoListResponsePlayerInfo> recommended = P2P.P2PBridge.GetRemoteRecommendList(a, maxRecommend);
            if (recommended.Count < maxRecommend)
            {
                recommended.AddRange(Player.collection.Find(p => p.PlayerData.Id != a.PlayerData.Id).ToEnumerable()
                    .Where(p => !a.Social.Friends.ContainsKey(Id(p)) && !a.Social.Blocked.ContainsKey(Id(p)) && !p.Social.Blocked.ContainsKey(Id(a)))
                    .OrderByDescending(p => p.PlayerData.LastLoginTime).ThenBy(p => p.PlayerData.Id)
                    .Take(maxRecommend - recommended.Count).Select(PlayerModule.ToPlayerInfo));
            }
            response.RecommendFriendsList = recommended;
            a.Social.RecommendTime = now; a.SaveChecked();
            response.RefreshTime = checked(now + (uint)Setting("FriendRecommendIntervalTime"));
        });
        session.SendResponse(response, packet.Id);
    }

    // What a peer sends arrives while the player's own requests are being handled. It changes and saves the same player,
    // so it waits its turn like a request does.
    private static void ForEachPlayerLocked(Action<Session, Player> action)
    {
        foreach (Session session in Server.Instance.Sessions.Values)
            session.TryExecuteLocked(() => action(session, session.player));
    }

    internal static void OnP2PFriendApply(uint fromUid)
    {
        uint now = Now;
        ForEachPlayerLocked((session, p) =>
        {
            if (p.Social.Blocked.ContainsKey(fromUid)) return;
            if (p.Social.Friends.ContainsKey(fromUid))
            {
                // Accepted before, but they never heard of it: they were offline or have started again since.
                P2P.P2PBridge.SendFriendAccept(fromUid);
                return;
            }
            if (!p.Social.Applications.ContainsKey(fromUid) && p.Social.Applications.Count >= Setting("FriendMaxAcceptApplyCount")) return;
            bool hadApplication = p.Social.Applications.TryGetValue(fromUid, out uint application);
            p.Social.Applications[fromUid] = now;
            try { p.SaveChecked(); }
            catch
            {
                if (hadApplication) p.Social.Applications[fromUid] = application;
                else p.Social.Applications.Remove(fromUid);
                throw;
            }
            session.SendPush(new NotifyAddApply { ApplyId = fromUid, CreateTime = now });
        });
    }

    internal static void OnP2PFriendAccepted(uint fromUid)
    {
        uint now = Now;
        ForEachPlayerLocked((session, p) =>
        {
            long playerId = p.PlayerData.Id;
            if (!P2P.P2PBridge.HasOutboundFriendApply(playerId, fromUid)) return;
            if (p.Social.Friends.ContainsKey(fromUid))
            {
                P2P.P2PBridge.ConsumeOutboundFriendApply(playerId, fromUid);
                return;
            }
            if (p.Social.Blocked.ContainsKey(fromUid) || p.Social.Friends.Count >= Capacity(p))
            {
                // They already list this player as a friend.
                P2P.P2PBridge.SendFriendDelete(fromUid);
                P2P.P2PBridge.ConsumeOutboundFriendApply(playerId, fromUid);
                return;
            }
            p.Social.Friends[fromUid] = now;
            bool hadApplication = p.Social.Applications.Remove(fromUid, out uint application);
            try { p.SaveChecked(); }
            catch
            {
                p.Social.Friends.Remove(fromUid);
                if (hadApplication) p.Social.Applications[fromUid] = application;
                throw;
            }
            P2P.P2PBridge.ConsumeOutboundFriendApply(playerId, fromUid);
            session.SendPush(new NotifyAddFriend { PlayerId = fromUid, CreateTime = now });
        });
    }

    internal static void OnP2PFriendRefused(uint fromUid) =>
        ForEachPlayerLocked((session, p) =>
        {
            if (P2P.P2PBridge.ConsumeOutboundFriendApply(p.PlayerData.Id, fromUid))
                session.SendPush(new NotifyRefuseApply());
        });

    internal static void OnP2PFriendDeleted(uint fromUid) =>
        ForEachPlayerLocked((session, p) =>
        {
            if (!p.Social.Friends.Remove(fromUid, out uint friend)) return;
            bool hadRemark = p.Social.Remarks.Remove(fromUid, out var remark);
            bool hadApplication = p.Social.Applications.Remove(fromUid, out uint application);
            try { p.SaveChecked(); }
            catch
            {
                p.Social.Friends[fromUid] = friend;
                if (hadRemark) p.Social.Remarks[fromUid] = remark!;
                if (hadApplication) p.Social.Applications[fromUid] = application;
                throw;
            }
            session.SendPush(new NotifyDeleteFriend { PlayerId = fromUid });
        });
}
