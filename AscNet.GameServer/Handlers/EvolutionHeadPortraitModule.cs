using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.headportrait;
using AscNet.Table.V2.share.reward;

namespace AscNet.GameServer.Handlers;

internal static class EvolutionHeadPortraitModule
{
    // XEnumConst.CHARACTER.MAX_QUALITY (SSS+)
    private const int MaxCharacterQuality = 6;

    // CodeText.tsv: EvolutionHeadPortrait*
    private const int NotConfig = 20055401;
    private const int NotQualified = 20055402;
    private const int RewardAlreadyReceived = 20055403;
    private const int RewardSendFailed = 20055404;

    private static readonly Lazy<Dictionary<int, EvolutionHeadPortraitLinkTable>> LinksByCharacterId = new(() =>
        TableReaderV2.Parse<EvolutionHeadPortraitLinkTable>()
            .Where(row => row.CharacterId > 0 && row.HeadPortraitId > 0)
            .ToDictionary(row => row.CharacterId));

    private static readonly Lazy<Dictionary<int, EvolutionHeadPortraitLinkTable>> LinksByHeadPortraitId = new(() =>
        TableReaderV2.Parse<EvolutionHeadPortraitLinkTable>()
            .Where(row => row.CharacterId > 0 && row.HeadPortraitId > 0)
            .ToDictionary(row => row.HeadPortraitId));

    internal static EvolutionHeadPortraitData BuildLoginData(Player player) => new()
    {
        ReceivedCharacterIds = [.. (player.EvolutionHeadPortraitReceivedCharacterIds ?? []).Distinct().Order()],
        ConsumedEffectCharacterIds = [.. (player.EvolutionHeadPortraitConsumedEffectCharacterIds ?? []).Distinct().Order()]
    };

    internal static NotifyEvolutionHeadPortraitData BuildNotify(Player player) => new()
    {
        Data = BuildLoginData(player)
    };

    private static bool IsCharacterQualified(Character character, int characterId) =>
        character.Characters.Any(owned => owned.Id == (uint)characterId && owned.Quality >= MaxCharacterQuality);

    internal static bool HasEvolutionDynamicHead(Character character, int characterId) =>
        LinksByCharacterId.Value.ContainsKey(characterId) && IsCharacterQualified(character, characterId);

    internal static bool ReconcileOwnedCharacters(Session session, List<HeadPortraitList>? grantedHeads = null)
    {
        session.player.EvolutionHeadPortraitReceivedCharacterIds ??= [];
        bool changed = false;
        foreach (CharacterData owned in session.character.Characters)
        {
            if (owned.Quality < MaxCharacterQuality || owned.Id > int.MaxValue)
                continue;
            int characterId = (int)owned.Id;
            if (!LinksByCharacterId.Value.TryGetValue(characterId, out EvolutionHeadPortraitLinkTable? link))
                continue;
            int beforeHeads = grantedHeads?.Count ?? session.player.HeadPortraits.Count;
            RewardHandler.UnlockHeadPortraitReward(link.HeadPortraitId, session, grantedHeads);
            int afterHeads = grantedHeads?.Count ?? session.player.HeadPortraits.Count;
            if (afterHeads > beforeHeads)
                changed = true;
            if (!session.player.EvolutionHeadPortraitReceivedCharacterIds.Contains(characterId))
            {
                session.player.EvolutionHeadPortraitReceivedCharacterIds.Add(characterId);
                changed = true;
            }
        }
        return changed;
    }

    [RequestPacketHandler("ReceiveEvolutionHeadPortraitRewardRequest")]
    public static void ReceiveEvolutionHeadPortraitRewardRequestHandler(Session session, Packet.Request packet)
    {
        ReceiveEvolutionHeadPortraitRewardRequest request = packet.Deserialize<ReceiveEvolutionHeadPortraitRewardRequest>();
        ReceiveEvolutionHeadPortraitRewardResponse response = new();
        lock (session.player)
        {
            if (request.HeadPortraitId <= 0
                || !LinksByHeadPortraitId.Value.TryGetValue(request.HeadPortraitId, out EvolutionHeadPortraitLinkTable? link))
            {
                response.Code = NotConfig;
                session.SendResponse(response, packet.Id);
                return;
            }

            if (!IsCharacterQualified(session.character, link.CharacterId))
            {
                response.Code = NotQualified;
                session.SendResponse(response, packet.Id);
                return;
            }

            session.player.EvolutionHeadPortraitReceivedCharacterIds ??= [];
            if (session.player.EvolutionHeadPortraitReceivedCharacterIds.Contains(link.CharacterId))
            {
                response.Code = RewardAlreadyReceived;
                session.SendResponse(response, packet.Id);
                return;
            }

            List<RewardGoodsTable> goods = link.RewardId > 0
                ? RewardHandler.GetRewardGoods(link.RewardId)
                : [];
            if (goods.Count == 0)
            {
                response.Code = RewardSendFailed;
                session.SendResponse(response, packet.Id);
                return;
            }

            string claimKey = $"evolution-head-portrait:{session.player.PlayerData.Id}:{link.CharacterId}";
            RewardApplicationResult application = RewardHandler.ApplyRewardsOnceAndPersist(
                [new RewardGrant(claimKey, goods)], session);

            session.player.EvolutionHeadPortraitReceivedCharacterIds.Add(link.CharacterId);
            try
            {
                session.player.SaveChecked();
            }
            catch
            {
                session.player.EvolutionHeadPortraitReceivedCharacterIds.Remove(link.CharacterId);
                throw;
            }

            application.SendPushes(session);
            session.SendPush(BuildNotify(session.player));
            response.RewardGoods = application.RewardGoods;
        }

        session.SendResponse(response, packet.Id);
    }

    [RequestPacketHandler("ConsumeEvolutionHeadPortraitEffectRequest")]
    public static void ConsumeEvolutionHeadPortraitEffectRequestHandler(Session session, Packet.Request packet)
    {
        ConsumeEvolutionHeadPortraitEffectRequest request = packet.Deserialize<ConsumeEvolutionHeadPortraitEffectRequest>();
        ConsumeEvolutionHeadPortraitEffectResponse response = new();
        lock (session.player)
        {
            if (request.CharacterId <= 0
                || !LinksByCharacterId.Value.TryGetValue(request.CharacterId, out _))
            {
                response.Code = NotConfig;
                session.SendResponse(response, packet.Id);
                return;
            }

            if (!IsCharacterQualified(session.character, request.CharacterId))
            {
                response.Code = NotQualified;
                session.SendResponse(response, packet.Id);
                return;
            }

            session.player.EvolutionHeadPortraitConsumedEffectCharacterIds ??= [];
            if (!session.player.EvolutionHeadPortraitConsumedEffectCharacterIds.Contains(request.CharacterId))
            {
                session.player.EvolutionHeadPortraitConsumedEffectCharacterIds.Add(request.CharacterId);
                try
                {
                    session.player.SaveChecked();
                }
                catch
                {
                    session.player.EvolutionHeadPortraitConsumedEffectCharacterIds.Remove(request.CharacterId);
                    throw;
                }
                session.SendPush(BuildNotify(session.player));
            }
        }

        session.SendResponse(response, packet.Id);
    }
}
