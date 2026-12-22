using System.Text;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer.Game;
using MessagePack;
using MongoDB.Driver;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Handlers;

internal static class ProfileModule
{
    private const int MaxRemoteShowcaseBytes = 58_000;
    private const int MaxRemoteGatherIds = 512;
    internal const int ShowcaseTransientErrorCode = -1;
    private static readonly JsonSerializerSettings ShowcaseJsonSettings = new()
    {
        DefaultValueHandling = DefaultValueHandling.Ignore,
        NullValueHandling = NullValueHandling.Ignore
    };

    private static object? NormalizeJsonToken(object? value) => value switch
    {
        JValue jv => NormalizePrimitive(jv.Value),
        JObject jo => jo.Properties().ToDictionary(p => p.Name, p => NormalizeJsonToken(p.Value), StringComparer.Ordinal),
        JArray ja => ja.Select(item => NormalizeJsonToken(item)).ToList(),
        _ => NormalizePrimitive(value)
    };

    private static object? NormalizePrimitive(object? value) => value switch
    {
        null or bool or sbyte or byte or short or ushort or int or uint or long or ulong or float or double or string => value,
        _ => null
    };

    internal static void SanitizeRemoteTitleResponse(QueryPlayerTitleResponse rsp)
    {
        rsp.Titles = (rsp.Titles ?? []).Where(t => t is not null).Take(512).ToList();
        foreach (var title in rsp.Titles)
            title.ExpandInfo = NormalizeJsonToken(title.ExpandInfo);
        rsp.Walls = (rsp.Walls ?? []).Where(w => w is not null).Take(32).ToList();
        foreach (var wall in rsp.Walls)
            wall.CollectionSetInfos = (wall.CollectionSetInfos ?? []).Take(64).Select(item => (dynamic)NormalizeJsonToken(item)!).Where(x => x is not null).ToList();
    }

    internal static void SanitizeRemoteCharacterInfoResponse(QueryCharacterInfoResponse rsp)
    {
        if (rsp.CharacterData is not null)
            rsp.CharacterData.Ability = Math.Max(0, rsp.CharacterData.Ability);
        rsp.EquipData = (rsp.EquipData ?? []).Where(e => e is not null).Take(32).ToList();
        foreach (var equip in rsp.EquipData)
            equip.AwakeSlotList = (equip.AwakeSlotList ?? []).Take(16).Select(item => (dynamic)NormalizeJsonToken(item)!).Where(x => x is not null).ToList();
        rsp.AssignChapterRecords = (rsp.AssignChapterRecords ?? []).Where(r => r is not null).Take(64).Select<object, object>(record =>
        {
            if (record is JObject jo)
            {
                try
                {
                    if (jo.ToObject<AssignChapterInfo>() is { } typed)
                        return typed;
                }
                catch { }
            }
            return NormalizeJsonToken(record)!;
        }).Where(x => x is not null).ToList();
        rsp.AwarenessSetPositions = (rsp.AwarenessSetPositions ?? []).Take(64).ToList();
    }

    internal static void Respond(Session session, Packet.Request packet, int code) => session.SendResponse(packet.Name[..^7] + "Response", MessagePackSerializer.Serialize(new ProfileResult { Code = code }), packet.Id);
    internal static Player? Target(Session session, long id) => id == session.player.PlayerData.Id ? session.player : Server.Instance.SessionFromUID(id)?.player ?? Player.TryFromPlayerId(id);
    internal static bool TryRemotePeer(long id, out P2P.P2PPeerRecord peer)
    {
        if (id > 0 && id <= uint.MaxValue && P2P.P2PBridge.IsSyntheticPeerUid((uint)id))
            return P2P.P2PBridge.TryGetPeerRecord((uint)id, out peer);
        peer = null!;
        return false;
    }
    internal static bool VisibleForRemote(Player target, uint remoteViewerUid, long setting) =>
        setting == 1 || (setting == 2 && target.Social.Friends.ContainsKey(remoteViewerUid));

    private static CharacterData WithComputedAbility(Session session, CharacterData source, bool compact) => new()
    {
        Id = source.Id,
        Level = source.Level,
        Exp = source.Exp,
        Quality = source.Quality,
        InitQuality = source.InitQuality,
        Star = source.Star,
        Grade = source.Grade,
        SkillList = compact ? [] : source.SkillList,
        EnhanceSkillList = compact ? [] : source.EnhanceSkillList,
        MagicList = compact ? [] : source.MagicList,
        FashionId = source.FashionId,
        CreateTime = source.CreateTime,
        TrustLv = source.TrustLv,
        TrustExp = source.TrustExp,
        Ability = (int)Math.Clamp(CharacterPower.Calculate(session, source), 0, int.MaxValue),
        LiberateLv = source.LiberateLv,
        CharacterHeadInfo = source.CharacterHeadInfo,
        LiberateAureoleId = source.LiberateAureoleId,
        NewFlag = source.NewFlag,
        RandomFashion = source.RandomFashion,
        CollectState = source.CollectState,
        IsEnhanceSkillNotice = source.IsEnhanceSkillNotice,
        CharacterType = source.CharacterType
    };

    internal static (int Code, string PayloadJson) BuildLocalShowcasePayload(
        Session session,
        uint remoteViewerUid,
        string section,
        long characterId)
    {
        Player target = session.player;
        Character? characters = session.character;
        var p = target.PlayerData;
        var setting = p.AppearanceSettingInfo ?? new AppearanceSettingInfo();

        object? payload;
        int code = 0;
        switch (section)
        {
            case "detail":
                payload = new Dictionary<string, object?>
                {
                    ["Birthday"] = p.Birthday,
                    ["Gender"] = p.Gender,
                    ["HonorLevel"] = p.HonorLevel,
                    ["Likes"] = p.Likes,
                    ["DisplayCharId"] = p.DisplayCharId,
                    ["DisplayCharIdList"] = p.DisplayCharIdList,
                    ["AppearanceShowType"] = p.AppearanceShowType,
                    ["AppearanceSettingInfo"] = setting,
                    ["LastLoginTime"] = p.LastLoginTime,
                    ["CreateTime"] = p.CreateTime,
                    ["MedalInfos"] = VisibleForRemote(target, remoteViewerUid, setting.TitleType)
                        ? target.UnlockedMedals.Select(m => new NotifyMedalData.NotifyMedalDataMedalInfo { Id = m.Id, Time = m.Time, KeepTime = m.KeepTime }).ToList()
                        : new List<NotifyMedalData.NotifyMedalDataMedalInfo>(),
                    ["AchievementDetail"] = new Dictionary<string, object>
                    {
                        ["Achievement"] = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.task.TaskTable>().Count(t => t.Type == 4 && target.MissionProgress.ClaimedTaskIds.Contains(t.Id)),
                        ["TotalAchievement"] = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.task.TaskTable>().Count(t => t.Type == 4)
                    },
                    ["AssistCharacterDetail"] = VisibleForRemote(target, remoteViewerUid, setting.CharacterType)
                        && characters?.Characters.FirstOrDefault(c => c.Id == target.AssistCharacterId) is { } assist
                        ? WithComputedAbility(session, assist, compact: true)
                        : null,
                    ["DormDetail"] = VisibleForRemote(target, remoteViewerUid, setting.DormitoryType)
                        && target.Dorm.Rooms.FirstOrDefault(r => r.Id == setting.DormitoryId) is { } room
                        ? new Dictionary<string, object> { ["DormitoryId"] = room.Id, ["DormitoryName"] = room.Name }
                        : null,
                    ["CurrentWearNameplate"] = characters?.GetCurrentWearNameplate(DateTimeOffset.UtcNow.ToUnixTimeSeconds()) ?? 0,
                    ["GatherIds"] = target.GatherRewards.Take(MaxRemoteGatherIds).ToList(),
                    ["GuildDetail"] = GuildModule.FindMembership(p.Id) is { } guild
                        ? new Dictionary<string, object> { ["GuildId"] = guild.Id, ["GuildName"] = guild.Name, ["GuildRankLevel"] = GuildModule.Rank(guild, p.Id) }
                        : null,
                    ["MentorDetail"] = MentorModule.BuildProfileDetail(target)
                };
                break;

            case "characters":
                if (!VisibleForRemote(target, remoteViewerUid, setting.CharacterType))
                    return (20037002, string.Empty);
                payload = new QueryPlayerCharacterListResponse
                {
                    Code = 0,
                    CharacterShows = (characters?.Characters ?? [])
                        .Where(c => p.AppearanceShowType == 0 || p.ShowCharacters.Contains(c.Id))
                        .Select(c => WithComputedAbility(session, c, compact: true))
                        .ToList()
                };
                break;

            case "fashions":
                if (!VisibleForRemote(target, remoteViewerUid, setting.FashionType))
                    return (20037002, string.Empty);
                payload = new QueryPlayerFashionResponse
                {
                    Code = 0,
                    Fashions = characters?.Fashions.Select(f => f.Id).ToList() ?? [],
                    FashionColors = characters?.FashionColors ?? []
                };
                break;

            case "weapon_fashions":
                if (!VisibleForRemote(target, remoteViewerUid, setting.WeaponFashionType))
                    return (20037002, string.Empty);
                payload = new QueryPlayerWeaponFashionResponse
                {
                    Code = 0,
                    WeaponFashions = (characters?.WeaponFashions ?? []).Select(f => f.Id).ToList()
                };
                break;

            case "titles":
                if (!VisibleForRemote(target, remoteViewerUid, setting.TitleType))
                    return (20037002, string.Empty);
                var metadata = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.scoretitle.ScoreTitleTable>().ToDictionary(x => x.Id);
                List<ProfileWall> walls = ProfileShowcaseModule.ReadWallsReadOnly(target);
                payload = new QueryPlayerTitleResponse
                {
                    Code = 0,
                    Titles = (characters?.ScoreTitles ?? [])
                        .Where(t => !target.Profile.HideCollection && (!metadata.TryGetValue((int)t.Id, out var row) || !target.Profile.HiddenTitleTypes.Contains(row.Type)))
                        .ToList(),
                    Walls = walls
                        .Where(w => !target.Profile.HideCollection && w.IsShow)
                        .Select(ProfileShowcaseModule.WireWall)
                        .ToList()
                };
                break;

            case "character_info":
                if (!VisibleForRemote(target, remoteViewerUid, setting.CharacterType))
                    return (20037002, string.Empty);
                if (p.AppearanceShowType != 0 && !p.ShowCharacters.Contains(characterId))
                    return (20037003, string.Empty);
                var foundChar = characters?.Characters.FirstOrDefault(x => x.Id == characterId);
                if (foundChar is null)
                    return (20037004, string.Empty);
                payload = new QueryCharacterInfoResponse
                {
                    Code = 0,
                    CharacterData = WithComputedAbility(session, foundChar, compact: false),
                    EquipData = characters!.Equips.Where(x => x.CharacterId == characterId).ToList(),
                    PartnerData = characters.Partners.FirstOrDefault(x => x.CharacterId == characterId),
                    WeaponFashionId = characters.WeaponFashions.FirstOrDefault(x => x.UseCharacterList.Contains(checked((int)characterId)))?.Id ?? 0,
                    AssignChapterRecords = target.Assign.Chapters.Select(record => (object)new AssignChapterInfo { ChapterId = record.ChapterId, CharacterId = record.CharacterId, IsGetReward = record.IsGetReward }).ToList(),
                    AwarenessSetPositions = AwarenessModule.SetPositions(target)
                };
                break;

            default:
                return (5, string.Empty);
        }

        string json = JsonConvert.SerializeObject(payload, ShowcaseJsonSettings);
        if (section == "characters" && payload is QueryPlayerCharacterListResponse charList && Encoding.UTF8.GetByteCount(json) > MaxRemoteShowcaseBytes)
        {
            HashSet<long> featured = p.ShowCharacters.ToHashSet();
            List<CharacterData> ranked = charList.CharacterShows
                .OrderByDescending(c => featured.Contains(c.Id))
                .ThenByDescending(c => c.Ability)
                .ToList();
            int low = 0, high = ranked.Count, best = 0;
            while (low <= high)
            {
                int mid = (low + high) / 2;
                charList.CharacterShows = ranked.Take(mid).ToList();
                string candidate = JsonConvert.SerializeObject(charList, ShowcaseJsonSettings);
                if (Encoding.UTF8.GetByteCount(candidate) <= MaxRemoteShowcaseBytes)
                {
                    best = mid;
                    json = candidate;
                    low = mid + 1;
                }
                else
                {
                    high = mid - 1;
                }
            }
            if (best == 0)
                return (ShowcaseTransientErrorCode, string.Empty);
        }
        if (Encoding.UTF8.GetByteCount(json) > MaxRemoteShowcaseBytes)
            return (ShowcaseTransientErrorCode, string.Empty);
        return (code, json);
    }

    internal static void HandleRemoteShowcaseRequest(string requestId, string fromPeer, uint fromUid, string section, long characterId)
    {
        Session? local = Server.Instance.Sessions.Values.FirstOrDefault(s => s.IsAuthenticated);
        if (local is null)
        {
            P2P.P2PBridge.ReplyProfileShowcase(requestId, 20037001, string.Empty);
            return;
        }
        if (!local.StateGate.Wait(500))
        {
            P2P.P2PBridge.ReplyProfileShowcase(requestId, ShowcaseTransientErrorCode, string.Empty);
            return;
        }
        try
        {
            (int code, string json) = BuildLocalShowcasePayload(local, fromUid, section, characterId);
            P2P.P2PBridge.ReplyProfileShowcase(requestId, code, json);
        }
        catch
        {
            P2P.P2PBridge.ReplyProfileShowcase(requestId, ShowcaseTransientErrorCode, string.Empty);
        }
        finally
        {
            local.StateGate.Release();
        }
    }

    internal static Dictionary<string, object?> RemoteDetail(P2P.P2PPeerRecord peer)
    {
        P2P.P2PPeerProfile? prof = peer.Profile;
        int level = Math.Max(1, prof?.Level ?? 1);
        return new()
        {
            ["Id"] = (long)peer.Uid,
            ["Name"] = P2P.P2PBridge.DisplayName(peer.PeerId, prof),
            ["Level"] = (long)level,
            ["Sign"] = prof?.Sign ?? string.Empty,
            ["Birthday"] = null,
            ["Gender"] = 0,
            ["HonorLevel"] = (long)Math.Max(0, prof?.HonorLevel ?? 0),
            ["Likes"] = (long)Math.Max(0, prof?.Likes ?? 0),
            ["CurrHeadPortraitId"] = (long)(prof?.HeadPortraitId > 0 ? prof.HeadPortraitId : P2P.P2PBridge.DefaultHeadPortraitId),
            ["CurrHeadFrameId"] = (long)(prof?.HeadFrameId > 0 ? prof.HeadFrameId : (uint)P2P.P2PBridge.DefaultHeadFrameId),
            ["CurrMedalId"] = (long)(prof?.MedalId ?? 0),
            ["DisplayCharId"] = 0L,
            ["DisplayCharIdList"] = Array.Empty<long>(),
            ["AppearanceShowType"] = 0,
            ["AppearanceSettingInfo"] = new AppearanceSettingInfo { TitleType = 3, CharacterType = 3, FashionType = 3, WeaponFashionType = 3, DormitoryType = 3, DormitoryId = 0 },
            ["LastLoginTime"] = peer.UpdatedAt,
            ["CreateTime"] = peer.UpdatedAt,
            ["MedalInfos"] = new List<NotifyMedalData.NotifyMedalDataMedalInfo>(),
            ["AchievementDetail"] = new Dictionary<string, object>
            {
                ["Achievement"] = 0,
                ["TotalAchievement"] = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.task.TaskTable>().Count(t => t.Type == 4)
            },
            ["AssistCharacterDetail"] = null,
            ["DormDetail"] = null,
            ["CurrentWearNameplate"] = Math.Max(0, prof?.NameplateId ?? 0),
            ["GatherIds"] = Array.Empty<long>(),
            ["GuildDetail"] = P2P.P2PBridge.SanitizeUntrustedText(prof?.GuildName, 64) is { Length: > 0 } guildName
                ? new Dictionary<string, object> { ["GuildId"] = 0L, ["GuildName"] = guildName, ["GuildRankLevel"] = 0 }
                : null,
            ["MentorDetail"] = MentorModule.BuildRemoteProfileDetail(level)
        };
    }

    internal static Dictionary<string, object?> MergeRemoteDetail(P2P.P2PPeerRecord peer, string json)
    {
        Dictionary<string, object?> detail = RemoteDetail(peer);
        if (string.IsNullOrWhiteSpace(json))
            return detail;
        try
        {
            JObject obj = JObject.Parse(json);
            if (obj["Birthday"] is JObject bdayObj && bdayObj.ToObject<Birthday>() is { } bday) detail["Birthday"] = bday;
            if (obj["Gender"] is JValue g && g.Type is JTokenType.Integer) detail["Gender"] = g.Value<int>();
            if (obj["HonorLevel"] is JValue h && h.Type is JTokenType.Integer) detail["HonorLevel"] = Math.Max(0L, h.Value<long>());
            if (obj["Likes"] is JValue l && l.Type is JTokenType.Integer) detail["Likes"] = Math.Max(0L, l.Value<long>());
            if (obj["DisplayCharId"] is JValue dc && dc.Type is JTokenType.Integer) detail["DisplayCharId"] = dc.Value<long>();
            if (obj["DisplayCharIdList"] is JArray dcl) detail["DisplayCharIdList"] = (dcl.ToObject<List<long>>() ?? []).Take(16).ToList();
            if (obj["AppearanceShowType"] is JValue ast && ast.Type is JTokenType.Integer) detail["AppearanceShowType"] = ast.Value<int>();
            if (obj["AppearanceSettingInfo"] is JObject asi && asi.ToObject<AppearanceSettingInfo>() is { } parsedSetting) detail["AppearanceSettingInfo"] = parsedSetting;
            if (obj["LastLoginTime"] is JValue llt && llt.Type is JTokenType.Integer) detail["LastLoginTime"] = llt.Value<long>();
            if (obj["CreateTime"] is JValue ct && ct.Type is JTokenType.Integer) detail["CreateTime"] = ct.Value<long>();
            if (obj["MedalInfos"] is JArray mi && mi.ToObject<List<NotifyMedalData.NotifyMedalDataMedalInfo>>() is { } medals) detail["MedalInfos"] = medals.Take(128).ToList();
            if (obj["AchievementDetail"] is JObject ad)
            {
                detail["AchievementDetail"] = new Dictionary<string, object>
                {
                    ["Achievement"] = Math.Max(0, ad.Value<int>("Achievement")),
                    ["TotalAchievement"] = Math.Max(0, ad.Value<int>("TotalAchievement"))
                };
            }
            if (obj["AssistCharacterDetail"] is JObject ac && ac.ToObject<CharacterData>() is { } assistChar)
            {
                assistChar.Ability = Math.Max(0, assistChar.Ability);
                detail["AssistCharacterDetail"] = assistChar;
            }
            if (obj["DormDetail"] is JObject dd)
            {
                string dormName = P2P.P2PBridge.SanitizeUntrustedText(dd.Value<string>("DormitoryName"), 64);
                detail["DormDetail"] = new Dictionary<string, object>
                {
                    ["DormitoryId"] = dd.Value<int>("DormitoryId"),
                    ["DormitoryName"] = dormName
                };
            }
            if (obj["CurrentWearNameplate"] is JValue np && np.Type is JTokenType.Integer) detail["CurrentWearNameplate"] = Math.Max(0, np.Value<int>());
            if (obj["GatherIds"] is JArray gi) detail["GatherIds"] = (gi.ToObject<List<long>>() ?? []).Take(MaxRemoteGatherIds).ToList();
            if (obj["GuildDetail"] is JObject gd)
            {
                string guildName = P2P.P2PBridge.SanitizeUntrustedText(gd.Value<string>("GuildName"), 64);
                if (guildName.Length > 0)
                {
                    detail["GuildDetail"] = new Dictionary<string, object>
                    {
                        ["GuildId"] = 0L,
                        ["GuildName"] = guildName,
                        ["GuildRankLevel"] = 0
                    };
                }
            }
            if (obj["MentorDetail"] is JObject md)
            {
                detail["MentorDetail"] = new Dictionary<string, object>
                {
                    ["MentorType"] = md.Value<int>("MentorType"),
                    ["MentorId"] = md.Value<long>("MentorId")
                };
            }
        }
        catch { }
        return detail;
    }

    internal static Character? Characters(Session session, Player player) => player.PlayerData.Id == session.player.PlayerData.Id ? session.character : Server.Instance.SessionFromUID(player.PlayerData.Id)?.character ?? Character.collection.Find(x => x.Uid == player.PlayerData.Id).FirstOrDefault();
    internal static bool Visible(Player viewer, Player target, long setting) => viewer.PlayerData.Id == target.PlayerData.Id || setting == 1 || setting == 2 && target.Social.Friends.ContainsKey(checked((uint)viewer.PlayerData.Id));
    internal static int SetAppearance(Player player, Character characters, SetAppearanceRequest request)
    {
        var setting = request.AppearanceSettingInfo;
        if (setting is null || request.Characters is null || request.CharactersAppearanceType is < 0 or > 1 || new[] { setting.TitleType, setting.CharacterType, setting.FashionType, setting.WeaponFashionType, setting.DormitoryType }.Any(x => x is < 1 or > 3) || request.Characters.Count != request.Characters.Distinct().Count()) return 5;
        if (request.Characters.Any(id => !characters.Characters.Any(c => c.Id == id))) return 20000003;
        if (setting.DormitoryId != 0 && !player.Dorm.Rooms.Any(r => r.Id == setting.DormitoryId)) return 5;
        player.PlayerData.AppearanceShowType = request.CharactersAppearanceType;
        player.PlayerData.ShowCharacters = request.Characters.ToList();
        player.PlayerData.AppearanceSettingInfo = setting;
        return 0;
    }
    internal static Dictionary<string, object?> Detail(Player player, Character? characters, Player viewer)
    {
        var p = player.PlayerData;
        return new()
        {
            ["Id"] = p.Id, ["Name"] = p.Name, ["Level"] = p.Level, ["Sign"] = p.Sign,
            ["Birthday"] = p.Birthday, ["Gender"] = p.Gender, ["HonorLevel"] = p.HonorLevel,
            ["Likes"] = p.Likes, ["CurrHeadPortraitId"] = p.CurrHeadPortraitId, ["CurrHeadFrameId"] = p.CurrHeadFrameId,
            ["CurrMedalId"] = p.CurrMedalId, ["DisplayCharId"] = p.DisplayCharId, ["DisplayCharIdList"] = p.DisplayCharIdList,
            ["AppearanceShowType"] = p.AppearanceShowType, ["AppearanceSettingInfo"] = p.AppearanceSettingInfo,
            ["LastLoginTime"] = p.LastLoginTime, ["CreateTime"] = p.CreateTime,
            ["MedalInfos"] = player.UnlockedMedals.Where(_ => Visible(viewer, player, p.AppearanceSettingInfo.TitleType)).Select(m => new NotifyMedalData.NotifyMedalDataMedalInfo { Id = m.Id, Time = m.Time, KeepTime = m.KeepTime }).ToList(),
            ["AchievementDetail"] = new Dictionary<string, object>
            {
                ["Achievement"] = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.task.TaskTable>().Count(t => t.Type == 4 && player.MissionProgress.ClaimedTaskIds.Contains(t.Id)),
                ["TotalAchievement"] = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.task.TaskTable>().Count(t => t.Type == 4)
            },
            ["AssistCharacterDetail"] = Visible(viewer, player, p.AppearanceSettingInfo.CharacterType) ? characters?.Characters.FirstOrDefault(c => c.Id == player.AssistCharacterId) : null,
            ["DormDetail"] = Visible(viewer, player, p.AppearanceSettingInfo.DormitoryType) && player.Dorm.Rooms.FirstOrDefault(r => r.Id == p.AppearanceSettingInfo.DormitoryId) is { } room ? new Dictionary<string, object> { ["DormitoryId"] = room.Id, ["DormitoryName"] = room.Name } : null,
            // XUiPlayerInfoBase:104 passes any nonzero value to XUiPanelNameplate; a missing key is nil ~= 0 and aborts the screen.
            ["CurrentWearNameplate"] = characters?.GetCurrentWearNameplate(DateTimeOffset.UtcNow.ToUnixTimeSeconds()) ?? 0,
            // XExhibitionManager reads other players' collection progress from this list (pairs(nil) throws).
            ["GatherIds"] = player.GatherRewards,
            ["GuildDetail"] = GuildModule.FindMembership(p.Id) is { } guild
                ? new Dictionary<string, object> { ["GuildId"] = guild.Id, ["GuildName"] = guild.Name, ["GuildRankLevel"] = GuildModule.Rank(guild, p.Id) }
                : null,
            ["MentorDetail"] = MentorModule.BuildProfileDetail(player)
        };
    }
    [RequestPacketHandler("SetAppearanceRequest")]
    public static void SetAppearanceHandler(Session s, Packet.Request p)
    {
        int code = SetAppearance(s.player, s.character, p.Deserialize<SetAppearanceRequest>());
        if (code == 0) s.player.Save();
        s.SendResponse(new SetAppearanceResponse { Code = code }, p.Id);
    }
    [RequestPacketHandler("QueryPlayerDetailRequest")]
    public static void DetailHandler(Session s, Packet.Request p)
    {
        long playerId = p.Deserialize<QueryPlayerDetailRequest>().PlayerId;
        var target = Target(s, playerId);
        if (target is null && TryRemotePeer(playerId, out var remote))
        {
            P2P.P2PBridge.RequestPeerProfileRefresh(remote.Uid);
            Dictionary<string, object?> detail = P2P.P2PBridge.TryFetchRemoteShowcase(remote.Uid, "detail", 0, out int code, out string json) && code == 0
                ? MergeRemoteDetail(remote, json)
                : RemoteDetail(remote);
            s.SendResponse(new QueryPlayerDetailResponse { Code = 0, Detail = detail }, p.Id);
            return;
        }
        Dictionary<string, object?>? localDetail = null;
        s.StateGate.Wait();
        try
        {
            if (target is not null)
                localDetail = Detail(target, Characters(s, target), s.player);
        }
        finally { s.StateGate.Release(); }
        s.SendResponse(new QueryPlayerDetailResponse { Code = target is null ? 20037001 : 0, Detail = localDetail }, p.Id);
    }
    [RequestPacketHandler("QueryPlayerCharacterListRequest")]
    public static void CharacterListHandler(Session s, Packet.Request p)
    {
        long playerId = p.Deserialize<ProfilePlayerRequest>().PlayerId;
        var target = Target(s, playerId);
        if (target is null && TryRemotePeer(playerId, out var remote))
        {
            QueryPlayerCharacterListResponse remoteRsp = new() { Code = 20037002 };
            if (P2P.P2PBridge.TryFetchRemoteShowcase(remote.Uid, "characters", 0, out int code, out string json))
            {
                if (code == 0 && !string.IsNullOrWhiteSpace(json))
                {
                    try
                    {
                        if (JsonConvert.DeserializeObject<QueryPlayerCharacterListResponse>(json) is { } parsed)
                        {
                            parsed.Code = 0;
                            remoteRsp = parsed;
                        }
                    }
                    catch { remoteRsp = new() { Code = 20037002 }; }
                }
                else
                    remoteRsp.Code = code < 0 ? 20037002 : code;
            }
            s.SendResponse(remoteRsp, p.Id);
            return;
        }
        QueryPlayerCharacterListResponse response;
        s.StateGate.Wait();
        try
        {
            response = new QueryPlayerCharacterListResponse { Code = target is null ? 20037001 : !Visible(s.player, target, target.PlayerData.AppearanceSettingInfo.CharacterType) ? 20037002 : 0 };
            if (response.Code == 0 && target is not null) response.CharacterShows = (Characters(s, target)?.Characters ?? []).Where(c => target.PlayerData.AppearanceShowType == 0 || target.PlayerData.ShowCharacters.Contains(c.Id)).ToList();
        }
        finally { s.StateGate.Release(); }
        s.SendResponse(response, p.Id);
    }
    [RequestPacketHandler("QueryPlayerFashionRequest")]
    public static void FashionHandler(Session s, Packet.Request p)
    {
        long playerId = p.Deserialize<ProfilePlayerRequest>().PlayerId;
        var target = Target(s, playerId);
        if (target is null && TryRemotePeer(playerId, out var remote))
        {
            QueryPlayerFashionResponse remoteRsp = new() { Code = 20037002 };
            if (P2P.P2PBridge.TryFetchRemoteShowcase(remote.Uid, "fashions", 0, out int code, out string json))
            {
                if (code == 0 && !string.IsNullOrWhiteSpace(json))
                {
                    try
                    {
                        if (JsonConvert.DeserializeObject<QueryPlayerFashionResponse>(json) is { } parsed)
                        {
                            parsed.Code = 0;
                            remoteRsp = parsed;
                        }
                    }
                    catch { remoteRsp = new() { Code = 20037002 }; }
                }
                else
                    remoteRsp.Code = code < 0 ? 20037002 : code;
            }
            s.SendResponse(remoteRsp, p.Id);
            return;
        }
        QueryPlayerFashionResponse response;
        s.StateGate.Wait();
        try
        {
            response = new QueryPlayerFashionResponse { Code = target is null ? 20037001 : !Visible(s.player, target, target.PlayerData.AppearanceSettingInfo.FashionType) ? 20037002 : 0 };
            if (response.Code == 0 && target is not null && Characters(s, target) is { } c) { response.Fashions = c.Fashions.Select(f => f.Id).ToList(); response.FashionColors = c.FashionColors; }
        }
        finally { s.StateGate.Release(); }
        s.SendResponse(response, p.Id);
    }
    [RequestPacketHandler("QueryPlayerWeaponFashionRequest")]
    public static void WeaponFashionHandler(Session s, Packet.Request p)
    {
        long playerId = p.Deserialize<ProfilePlayerRequest>().PlayerId;
        var target = Target(s, playerId);
        if (target is null && TryRemotePeer(playerId, out var remote))
        {
            QueryPlayerWeaponFashionResponse remoteRsp = new() { Code = 20037002 };
            if (P2P.P2PBridge.TryFetchRemoteShowcase(remote.Uid, "weapon_fashions", 0, out int code, out string json))
            {
                if (code == 0 && !string.IsNullOrWhiteSpace(json))
                {
                    try
                    {
                        if (JsonConvert.DeserializeObject<QueryPlayerWeaponFashionResponse>(json) is { } parsed)
                        {
                            parsed.Code = 0;
                            remoteRsp = parsed;
                        }
                    }
                    catch { remoteRsp = new() { Code = 20037002 }; }
                }
                else
                    remoteRsp.Code = code < 0 ? 20037002 : code;
            }
            s.SendResponse(remoteRsp, p.Id);
            return;
        }
        QueryPlayerWeaponFashionResponse response;
        s.StateGate.Wait();
        try
        {
            response = new QueryPlayerWeaponFashionResponse { Code = target is null ? 20037001 : !Visible(s.player, target, target.PlayerData.AppearanceSettingInfo.WeaponFashionType) ? 20037002 : 0 };
            if (response.Code == 0 && target is not null) response.WeaponFashions = (Characters(s, target)?.WeaponFashions ?? []).Select(f => f.Id).ToList();
        }
        finally { s.StateGate.Release(); }
        s.SendResponse(response, p.Id);
    }
    [RequestPacketHandler("QueryPlayerTitleRequest")]
    public static void TitleHandler(Session s, Packet.Request p)
    {
        long playerId = p.Deserialize<ProfilePlayerRequest>().PlayerId;
        var target = Target(s, playerId);
        if (target is null && TryRemotePeer(playerId, out var remote))
        {
            QueryPlayerTitleResponse remoteRsp = new() { Code = 20037002 };
            if (P2P.P2PBridge.TryFetchRemoteShowcase(remote.Uid, "titles", 0, out int code, out string json))
            {
                if (code == 0 && !string.IsNullOrWhiteSpace(json))
                {
                    try
                    {
                        if (JsonConvert.DeserializeObject<QueryPlayerTitleResponse>(json) is { } parsed)
                        {
                            parsed.Code = 0;
                            SanitizeRemoteTitleResponse(parsed);
                            remoteRsp = parsed;
                        }
                    }
                    catch { remoteRsp = new() { Code = 20037002 }; }
                }
                else
                    remoteRsp.Code = code < 0 ? 20037002 : code;
            }
            s.SendResponse(remoteRsp, p.Id);
            return;
        }
        QueryPlayerTitleResponse response;
        s.StateGate.Wait();
        try
        {
            response = new QueryPlayerTitleResponse { Code = target is null ? 20037001 : !Visible(s.player, target, target.PlayerData.AppearanceSettingInfo.TitleType) ? 20037002 : 0 };
            if (response.Code == 0 && target is not null)
            {
                bool self = target.PlayerData.Id == s.player.PlayerData.Id;
                var metadata = AscNet.Common.Util.TableReaderV2.Parse<AscNet.Table.V2.share.scoretitle.ScoreTitleTable>().ToDictionary(x => x.Id);
                response.Titles = (Characters(s, target)?.ScoreTitles ?? []).Where(t => self || !target.Profile.HideCollection && (!metadata.TryGetValue((int)t.Id, out var row) || !target.Profile.HiddenTitleTypes.Contains(row.Type))).ToList();
                ProfileShowcaseModule.EnsureWalls(target);
                response.Walls = target.Profile.Walls.Where(w => self || !target.Profile.HideCollection && w.IsShow).Select(ProfileShowcaseModule.WireWall).ToList();
            }
        }
        finally { s.StateGate.Release(); }
        s.SendResponse(response, p.Id);
    }
    [RequestPacketHandler("QueryCharacterInfoRequest")]
    public static void CharacterInfoHandler(Session s, Packet.Request p)
    {
        var request = p.Deserialize<ProfilePlayerRequest>();
        var target = Target(s, request.PlayerId);
        if (target is null && TryRemotePeer(request.PlayerId, out var remote))
        {
            QueryCharacterInfoResponse remoteRsp = new() { Code = 20037002 };
            if (P2P.P2PBridge.TryFetchRemoteShowcase(remote.Uid, "character_info", request.CharacterId, out int code, out string json))
            {
                if (code == 0 && !string.IsNullOrWhiteSpace(json))
                {
                    try
                    {
                        if (JsonConvert.DeserializeObject<QueryCharacterInfoResponse>(json) is { } parsed)
                        {
                            parsed.Code = 0;
                            SanitizeRemoteCharacterInfoResponse(parsed);
                            remoteRsp = parsed;
                        }
                    }
                    catch { remoteRsp = new() { Code = 20037002 }; }
                }
                else
                    remoteRsp.Code = code < 0 ? 20037002 : code;
            }
            s.SendResponse(remoteRsp, p.Id);
            return;
        }
        QueryCharacterInfoResponse response;
        s.StateGate.Wait();
        try
        {
            response = new QueryCharacterInfoResponse { Code = target is null ? 20037001 : !Visible(s.player, target, target.PlayerData.AppearanceSettingInfo.CharacterType) ? 20037002 : target.PlayerData.AppearanceShowType != 0 && !target.PlayerData.ShowCharacters.Contains(request.CharacterId) ? 20037003 : 0 };
            if (response.Code == 0 && target is not null)
            {
                var c = Characters(s, target);
                response.CharacterData = c?.Characters.FirstOrDefault(x => x.Id == request.CharacterId);
                if (response.CharacterData is null) response.Code = 20037004;
                else if (c is not null)
                {
                    response.EquipData = c.Equips.Where(x => x.CharacterId == request.CharacterId).ToList();
                    response.PartnerData = c.Partners.FirstOrDefault(x => x.CharacterId == request.CharacterId);
                    response.WeaponFashionId = c.WeaponFashions.FirstOrDefault(x => x.UseCharacterList.Contains(checked((int)request.CharacterId)))?.Id ?? 0;
                    response.AssignChapterRecords = target.Assign.Chapters.Select(record => (object)new AssignChapterInfo { ChapterId = record.ChapterId, CharacterId = record.CharacterId, IsGetReward = record.IsGetReward }).ToList();
                    response.AwarenessSetPositions = AwarenessModule.SetPositions(target);
                }
            }
        }
        finally { s.StateGate.Release(); }
        s.SendResponse(response, p.Id);
    }
}
