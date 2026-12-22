using AscNet.Common;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers.Drops;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.chat;
using AscNet.Table.V2.share.exhibition;
using AscNet.Table.V2.share.character.quality;
using AscNet.Table.V2.share.item;
using AscNet.Table.V2.share.reward;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.fashion;
using AscNet.Table.V2.share.headportrait;
using AscNet.Table.V2.share.condition;
using AscNet.Table.V2.share.scoretitle;
using AscNet.Table.V2.share.photomode;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace AscNet.GameServer.Handlers
{
    [MessagePack.MessagePackObject(true)]
    public sealed class NotifyChatEmoji
    {
        public NotifyChatLoginData.NotifyChatLoginDataUnlockEmoji Emoji { get; set; } = new();
    }

    public class Reward
    {
        public int Id;
        public int Count = 1;
        public int Level = 1;
        public RewardType Type;
        public bool IsRecycle;
        public bool NotifyAsRecycle;
        public int ConvertFrom;
        internal ChatEmojiRewardOutcome? EmojiOutcome;
        internal long? NameplateGrantTime;
        internal long? ChatBoardGrantTime;
    }

    internal sealed record RewardGrant(
        string ClaimKey,
        IReadOnlyList<RewardGoodsTable> Goods,
        IReadOnlyDictionary<int, int>? Costs = null,
        int? EventCause = null,
        IReadOnlyDictionary<int, long>? CostRecycleTimes = null)
    {
        public RewardGrant(
            string claimKey,
            IReadOnlyList<RewardGoodsTable> goods,
            IReadOnlyDictionary<int, int>? costs,
            int? eventCause)
            : this(claimKey, goods, costs, eventCause, null)
        {
        }
    }

    internal sealed class RewardApplicationResult
    {
        public List<RewardGoods> RewardGoods { get; } = [];
        // Post-resolution outcomes (duplicate characters already converted to shards).
        internal List<Reward> ResolvedRewards { get; } = [];
        internal NotifyEquipDataList EquipData { get; } = new();
        internal FashionSyncNotify FashionData { get; } = new();
        internal NotifyCharacterDataList CharacterData { get; } = new();
        internal NotifyItemDataList ItemData { get; } = new();
        internal NotifyPartnerDataList PartnerData { get; } = new();
        internal NotifyWeaponFashionInfo WeaponFashionData { get; } = new();
        internal NotifyHeadPortraitInfos HeadPortraitData { get; } = new();
        internal bool DormFurnitureChanged { get; set; }
        internal bool ChatBoardChanged { get; set; }
        internal NotifyScoreTitleInfo ScoreTitleData { get; } = new() { IsLogined = true };
        internal bool ManualGuideChanged { get; set; }
        internal List<int> GatherRewardIds { get; } = [];
        internal List<NotifyChatLoginData.NotifyChatLoginDataUnlockEmoji> Emojis { get; } = [];
        internal bool DrawTicketChanged { get; set; }
        internal bool SkyTowerChanged { get; set; }
        internal List<NameplateData> Nameplates { get; } = [];
        internal List<int> BackgroundIds { get; } = [];
        internal List<int> MainUiSkinIds { get; } = [];
        internal Dictionary<int, int> RelinkItems { get; } = [];
        internal List<NotifyCommanderLevelUpdate> CommanderLevelUpdates { get; } = [];
        internal List<NotifyChatBoardInfo.NotifyChatBoardInfoChatBoard> ChatBoards { get; } = [];


        public void SendPushes(Session session)
        {
            bool manualChanged = ItemData.ItemDataList.Any(item => item.Id == WheelchairManualModule.ExperienceItemId)
                && WheelchairManualModule.RefreshProgress(session);
            if (manualChanged)
            {
                Item experience = session.inventory.Items.First(item => item.Id == WheelchairManualModule.ExperienceItemId);
                for (int index = 0; index < ItemData.ItemDataList.Count; index++)
                    if (ItemData.ItemDataList[index].Id == experience.Id)
                        ItemData.ItemDataList[index] = experience;
            }
            if (ItemData.ItemDataList.Count > 0)
                session.SendPush(ItemData);
            if (EquipData.EquipDataList.Count > 0)
                session.SendPush(EquipData);
            if (FashionData.FashionList.Count > 0 || FashionData.FashionColors.Count > 0)
                session.SendPush(FashionData);
            if (WeaponFashionData.WeaponFashionDataList.Count > 0)
                session.SendPush(WeaponFashionData);
            if (CharacterData.CharacterDataList.Count > 0)
                session.SendPush(CharacterData);
            if (PartnerData.PartnerDataList.Count > 0)
            {
                session.SendPush(PartnerData);
                PartnerModule.SyncArchive(session);
            }
            foreach (int id in GatherRewardIds)
                session.SendPush(new NotifyGatherReward { Id = id });
            if (HeadPortraitData.Heads.Count > 0)
                session.SendPush(HeadPortraitData);
            if (ScoreTitleData.Titles.Count > 0)
                session.SendPush(ScoreTitleData);
            foreach (var emoji in Emojis)
                session.SendPush(new NotifyChatEmoji { Emoji = emoji });
            foreach (NameplateData nameplate in Nameplates)
                session.SendPush(new NotifyNameplateInfo { Nameplate = nameplate });
            foreach (int backgroundId in BackgroundIds)
                session.SendPush(new NotifyAddBackground { BackgroundId = backgroundId });
            foreach (int mainUiSkinId in MainUiSkinIds)
                session.SendPush(new NotifyAddMainUiSkin { MainUiSkinId = mainUiSkinId });
            if (RelinkItems.Count > 0)
                DlcRelinkModule.PushRelinkItems(session, session.player, RelinkItems.Keys);
            foreach (NotifyCommanderLevelUpdate commanderUpdate in CommanderLevelUpdates)
                session.SendPush(commanderUpdate);
            foreach (var chatBoard in ChatBoards)
                session.SendPush(new NotifyChatBoardInfo { ChatBoard = chatBoard });
            // TRPG exploration exp is the cumulative count of item 61002: level/exp changes reach the client as NotifyTRPGBaseInfo.
            if (ItemData.ItemDataList.Any(item => item.Id == TrpgExplore.ExpItemId))
                session.SendPush(TrpgExplore.BaseInfoPush(session));
            if (manualChanged || ItemData.ItemDataList.Any(item => item.Id == Inventory.TeamExp))
                session.SendPush(WheelchairManualModule.BuildPayload(session, DateTimeOffset.UtcNow));
            else if (ManualGuideChanged)
                Game.WheelchairManualGuideManager.SendUpdate(session);
            if (DrawTicketChanged)
                session.SendPush(Game.DrawTicketManager.BuildNotify(session.player));
            // The client has no item-only SkyTower notify; its balances live in the activity data.
            if (SkyTowerChanged)
                session.SendPush(SkyTowerModule.BuildDataPush(session));
        }

        internal void AddPushes(RewardApplicationResult source)
        {
            ItemData.ItemDataList.AddRange(source.ItemData.ItemDataList);
            EquipData.EquipDataList.AddRange(source.EquipData.EquipDataList);
            FashionData.FashionList.AddRange(source.FashionData.FashionList);
            foreach ((int fashionId, List<int> colorIds) in source.FashionData.FashionColors)
            {
                if (!FashionData.FashionColors.TryGetValue(fashionId, out List<int>? merged))
                {
                    merged = [];
                    FashionData.FashionColors.Add(fashionId, merged);
                }
                foreach (int colorId in colorIds)
                {
                    if (!merged.Contains(colorId))
                        merged.Add(colorId);
                }
            }
            WeaponFashionData.WeaponFashionDataList.AddRange(
                source.WeaponFashionData.WeaponFashionDataList);
            CharacterData.CharacterDataList.AddRange(source.CharacterData.CharacterDataList);
            PartnerData.PartnerDataList.AddRange(source.PartnerData.PartnerDataList);
            PartnerData.OperateTypes.AddRange(source.PartnerData.OperateTypes);
            foreach (int id in source.GatherRewardIds)
            {
                if (!GatherRewardIds.Contains(id))
                    GatherRewardIds.Add(id);
            }
            foreach (int id in source.BackgroundIds)
            {
                if (!BackgroundIds.Contains(id))
                    BackgroundIds.Add(id);
            }
            foreach (int id in source.MainUiSkinIds)
            {
                if (!MainUiSkinIds.Contains(id))
                    MainUiSkinIds.Add(id);
            }
            foreach ((int relinkItemId, int relinkCount) in source.RelinkItems)
                RelinkItems[relinkItemId] = relinkCount;
            CommanderLevelUpdates.AddRange(source.CommanderLevelUpdates);
            foreach (var chatBoard in source.ChatBoards)
            {
                if (ChatBoards.All(entry => entry.Id != chatBoard.Id))
                    ChatBoards.Add(chatBoard);
            }
            foreach (HeadPortraitList head in source.HeadPortraitData.Heads)
            {
                if (!HeadPortraitData.Heads.Any(existing => existing.Id == head.Id))
                    HeadPortraitData.Heads.Add(head);
            }
            foreach (NotifyScoreTitleData.NotifyScoreTitleDataTitleInfo title in source.ScoreTitleData.Titles)
            {
                if (ScoreTitleData.Titles.All(existing => existing.Id != title.Id))
                    ScoreTitleData.Titles.Add(title);
            }
            DrawTicketChanged |= source.DrawTicketChanged;
            SkyTowerChanged |= source.SkyTowerChanged;
            DormFurnitureChanged |= source.DormFurnitureChanged;
            ChatBoardChanged |= source.ChatBoardChanged;
            Emojis.AddRange(source.Emojis);
            foreach (NameplateData nameplate in source.Nameplates)
                if (Nameplates.All(value => value.Id != nameplate.Id))
                    Nameplates.Add(nameplate);

        }
    }

    internal class RewardHandler
    {
        private static readonly Lazy<Dictionary<int, ScoreTitleTable>> ScoreTitles = new(() =>
            TableReaderV2.Parse<ScoreTitleTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<Dictionary<int, ChatBoardTable>> ChatBoards = new(() =>
            TableReaderV2.Parse<ChatBoardTable>().ToDictionary(row => row.Id));
        private static readonly Lazy<Dictionary<int, ConditionTable>> ScoreTitleConditions = new(() =>
            TableReaderV2.Parse<ConditionTable>().Where(row => row.Type == 15103).ToDictionary(row => row.Id));
        private static readonly Lazy<HashSet<int>> WeaponFashionItemIds = new(() =>
            TableReaderV2.Parse<ItemTable>()
                .Where(item => TryResolveWeaponFashionReward(item, out _))
                .Select(item => item.Id)
                .ToHashSet());
        private static readonly Lazy<IReadOnlyDictionary<int, IReadOnlyList<RewardGoodsTable>>> RewardGoodsByRewardId = new(() =>
        {
            Dictionary<int, List<RewardGoodsTable>> goodsByRewardId = [];
            Dictionary<int, List<List<RewardGoodsTable>>> rewardsByGoodsId = [];
            foreach (RewardTable reward in TableReaderV2.Parse<RewardTable>())
            {
                if (!goodsByRewardId.TryAdd(reward.Id, []))
                    continue;

                List<RewardGoodsTable> goods = goodsByRewardId[reward.Id];
                // The client's GetRewardList iterates every SubIds entry, so repeated ids are repeated grants.
                foreach (int subId in reward.SubIds)
                {
                    if (!rewardsByGoodsId.TryGetValue(subId, out List<List<RewardGoodsTable>>? rewards))
                    {
                        rewards = [];
                        rewardsByGoodsId.Add(subId, rewards);
                    }
                    rewards.Add(goods);
                }
            }

            foreach (RewardGoodsTable goods in TableReaderV2.Parse<RewardGoodsTable>())
            {
                if (rewardsByGoodsId.TryGetValue(goods.Id, out List<List<RewardGoodsTable>>? rewards))
                    foreach (List<RewardGoodsTable> rewardGoods in rewards)
                        rewardGoods.Add(goods);
            }

            return goodsByRewardId.ToDictionary(
                entry => entry.Key,
                entry => (IReadOnlyList<RewardGoodsTable>)entry.Value.ToArray());
        });

        public static RewardType? GetRewardType(RewardGoodsTable reward)
        {
            var idVal = (int)MathF.Floor((reward.TemplateId > 0 ? reward.TemplateId : reward.Id) / 1000000);

            return idVal switch
            {
                3 => RewardType.Equip,
                // Unknown, not used in RewardGoodsTable
                4 or 5 => null,
                6 => RewardType.Fashion,
                7 => RewardType.BaseEquip,
                _ => (RewardType)(idVal + 1),
            };
        }

        public static List<RewardGoodsTable> GetRewardGoods(int rewardId)
        {
            return RewardGoodsByRewardId.Value.TryGetValue(rewardId, out IReadOnlyList<RewardGoodsTable>? rewardGoods)
                ? new List<RewardGoodsTable>(rewardGoods)
                : [];
        }

        public static RewardApplicationResult ApplyRewards(
            IEnumerable<RewardGoodsTable> rewardGoods,
            Session session)
        {
            RewardApplicationResult result = new();
            List<Reward> rewards = PrepareRewards(rewardGoods, session, result);
            ApplyRewards(rewards, session, result);
            return result;
        }

        public static RewardApplicationResult ApplyRewards(
            IEnumerable<Reward> rewards,
            Session session)
        {
            RewardApplicationResult result = new();
            ApplyRewards(rewards, session, result);
            return result;
        }

        /// <summary>
        /// Like <see cref="ApplyRewards(IEnumerable{Reward}, Session)"/>, and also records what the rewards became after
        /// resolution (a coating becomes its weapon fashion, an owned character becomes shards) in
        /// <see cref="RewardApplicationResult.ResolvedRewards"/>.
        /// </summary>
        internal static RewardApplicationResult ApplyRewardsResolved(
            IEnumerable<Reward> rewards,
            Session session)
        {
            RewardApplicationResult result = new();
            List<Reward> resolved = ResolveRewards(rewards, session);
            result.ResolvedRewards.AddRange(resolved);
            ApplyResolvedRewards(resolved, session, result);
            return result;
        }

        public static RewardApplicationResult ApplyRewardsOnceAndPersist(
            IReadOnlyList<RewardGrant> grants,
            Session session)
        {
            if (grants.Count == 0)
                throw new ArgumentException("At least one reward grant is required.", nameof(grants));
            if (grants.Any(grant =>
                    string.IsNullOrWhiteSpace(grant.ClaimKey)
                    || grant.ClaimKey.Length > 128
                    || (grant.Goods.Count == 0 && grant.Costs is not { Count: > 0 })))
                throw new ArgumentException("Reward grants require a bounded claim key and configured goods or costs.", nameof(grants));
            if (grants.Select(grant => grant.ClaimKey).Distinct(StringComparer.Ordinal).Count() != grants.Count)
                throw new ArgumentException("Reward claim keys must be unique within a grant batch.", nameof(grants));
            if (grants.Any(grant => grant.Costs?.Any(cost =>
                    cost.Value <= 0 || !Inventory.IsValidClientItemId(cost.Key)) == true))
                throw new ArgumentException("Reward costs require known item IDs and positive amounts.", nameof(grants));

            Inventory originalInventory = session.inventory;
            Character originalCharacter = session.character;
            originalInventory.AppliedRewardClaims ??= [];
            originalCharacter.AppliedRewardClaims ??= [];

            bool hasCosts = false;
            bool hasItems = false;
            bool hasCharacters = false;
            bool hasEquips = false;
            bool hasFashions = false;
            bool hasWeaponFashions = false;
            bool hasFashionColors = false;
            bool hasPartners = false;
            bool hasScoreTitles = false;
            bool hasChatEmojis = false;
            bool hasNameplates = false;
            bool hasHeadPortraits = false;
            bool hasBackgrounds = false;
            bool hasMainUiSkins = false;
            bool hasFurniture = false;
            bool hasDrawTickets = false;
            bool hasSkyTower = false;
            bool hasChatBoards = false;
            bool hasRelinkItems = false;
            bool hasBigWorldMainlineItems = false;
            bool hasCommanderItems = false;
            bool hasDropHandler = false;
            bool allInventoryClaimed = true;
            bool allCharacterClaimed = true;

            foreach (RewardGrant grant in grants)
            {
                if (allInventoryClaimed && !originalInventory.AppliedRewardClaims.Contains(grant.ClaimKey, StringComparer.Ordinal))
                    allInventoryClaimed = false;
                if (allCharacterClaimed && !originalCharacter.AppliedRewardClaims.Contains(grant.ClaimKey, StringComparer.Ordinal))
                    allCharacterClaimed = false;
                if (grant.Costs is { Count: > 0 })
                    hasCosts = true;
                foreach (RewardGoodsTable goods in grant.Goods)
                {
                    switch (GetRewardType(goods))
                    {
                        case RewardType.Item:
                            hasItems = true;
                            if (WeaponFashionItemIds.Value.Contains(goods.TemplateId))
                                hasWeaponFashions = true;
                            else if (DropsHandlerFactory.GetDropHandler(goods.TemplateId) is not null)
                                hasDropHandler = true;
                            break;
                        case RewardType.Character:
                            hasCharacters = true;
                            hasItems = true;
                            hasEquips = true;
                            hasFashions = true;
                            break;
                        case RewardType.Equip:
                            hasEquips = true;
                            break;
                        case RewardType.Fashion:
                            hasFashions = true;
                            hasHeadPortraits = true;
                            break;
                        case RewardType.WeaponFashion:
                            hasWeaponFashions = true;
                            break;
                        case RewardType.FashionColor:
                            hasFashionColors = true;
                            break;
                        case RewardType.Partner:
                            hasPartners = true;
                            break;
                        case RewardType.Collection:
                            hasScoreTitles = true;
                            break;
                        case RewardType.ChatEmoji:
                            hasChatEmojis = true;
                            hasItems = true;
                            break;
                        case RewardType.Nameplate:
                            hasNameplates = true;
                            break;
                        case RewardType.HeadPortrait:
                            hasHeadPortraits = true;
                            break;
                        case RewardType.Background:
                            hasBackgrounds = true;
                            break;
                        case RewardType.MainUiSkin:
                            hasMainUiSkins = true;
                            hasItems = true;
                            break;
                        case RewardType.Furniture:
                            hasFurniture = true;
                            break;
                        case RewardType.DrawTicket:
                            hasDrawTickets = true;
                            break;
                        case RewardType.SkyTower:
                            hasSkyTower = true;
                            break;
                        case RewardType.ChatBoard:
                            hasChatBoards = true;
                            break;
                        case RewardType.RelinkItem:
                            hasRelinkItems = true;
                            break;
                        case RewardType.BigWorldMainlineItem:
                            hasBigWorldMainlineItems = true;
                            break;
                        case RewardType.CommanderItem:
                            hasCommanderItems = true;
                            break;
                    }
                }
            }

            if (hasDropHandler)
            {
                hasCharacters = hasEquips = hasFashions = hasWeaponFashions = hasFashionColors =
                    hasPartners = hasScoreTitles = hasChatEmojis = hasNameplates = hasHeadPortraits =
                    hasBackgrounds = hasMainUiSkins = hasFurniture = hasDrawTickets = hasSkyTower = hasChatBoards =
                    hasRelinkItems = hasBigWorldMainlineItems = hasCommanderItems = true;
            }

            List<HeadPortraitList>? originalHeadPortraits = hasHeadPortraits
                ? session.player.HeadPortraits
                    .Select(head => new HeadPortraitList
                    {
                        Id = head.Id,
                        LeftCount = head.LeftCount,
                        BeginTime = head.BeginTime
                    })
                    .ToList()
                : null;
            List<int>? originalGatherRewards = hasCharacters ? session.player.GatherRewards.ToList() : null;
            List<int>? originalBackgrounds = hasBackgrounds ? session.player.OwnedBackgroundIds?.ToList() : null;
            List<int>? originalMainUiSkins = hasMainUiSkins ? session.player.OwnedMainUiSkinIds?.ToList() : null;
            List<WheelchairManualGuideRewardReceipt> originalGuideReceipts = session.player.WheelchairManualGuideRewardReceipts;
            PlayerDormState? originalDorm = hasFurniture
                ? BsonSerializer.Deserialize<PlayerDormState>(session.player.Dorm.ToBson())
                : null;
            PlayerDrawState? originalDrawState = hasDrawTickets
                ? BsonSerializer.Deserialize<PlayerDrawState>((session.player.DrawState ?? new PlayerDrawState()).ToBson())
                : null;
            SkyTowerState? originalSkyTower = hasSkyTower
                ? BsonSerializer.Deserialize<SkyTowerState>(session.player.SkyTower.ToBson())
                : null;
            List<ChatBoardUnlockState>? originalChatBoards = hasChatBoards
                ? session.player.UnlockedChatBoards
                    .Select(board => new ChatBoardUnlockState
                    {
                        Id = board.Id,
                        GetTime = board.GetTime,
                        EndTime = board.EndTime
                    })
                    .ToList()
                : null;
            List<string>? originalChatBoardClaims = originalChatBoards is null
                ? null
                : (session.player.ChatBoardRewardClaims ?? []).ToList();
            Dictionary<int, int>? originalRelinkItems = hasRelinkItems
                ? DlcRelinkModule.SnapshotRelinkItems(session.player)
                : null;
            TransactionalV70State v70Tx = new();
            _ = hasBigWorldMainlineItems;
            _ = hasCommanderItems;

            bool mayMutateItems = (!allInventoryClaimed || hasDropHandler) && (hasCosts || hasItems);
            bool mayMutateEmojiPlans = hasChatEmojis || originalInventory.ChatEmojiRewardPlans is { Count: > 0 };
            Inventory stagedInventory = CreateStagedInventory(originalInventory, mayMutateItems, mayMutateEmojiPlans);

            bool cloneCharacterSubState = !allCharacterClaimed || hasDropHandler;
            Character stagedCharacter = allCharacterClaimed && !hasNameplates && !hasDropHandler
                ? originalCharacter
                : CreateStagedCharacter(
                    originalCharacter,
                    cloneCharacters: cloneCharacterSubState && hasCharacters,
                    cloneEquips: cloneCharacterSubState && hasEquips,
                    cloneFashions: cloneCharacterSubState && hasFashions,
                    cloneWeaponFashions: cloneCharacterSubState && hasWeaponFashions,
                    cloneFashionColors: cloneCharacterSubState && hasFashionColors,
                    clonePartners: cloneCharacterSubState && hasPartners,
                    cloneScoreTitles: cloneCharacterSubState && hasScoreTitles,
                    cloneChatEmojis: cloneCharacterSubState && hasChatEmojis,
                    cloneNameplates: hasNameplates);

            HashSet<int>? clonedItemIndices = null;
            session.inventory = stagedInventory;
            session.character = stagedCharacter;

            bool inventoryDirty = false;
            bool characterDirty = false;
            bool inventoryPersisted = false;
            bool characterPersisted = false;
            bool playerPersisted = false;
            bool playerDirty = false;
            try
            {
                // Completed plans are no longer needed; retain every partially saved outcome.
                foreach (string key in stagedInventory.ChatEmojiRewardPlans.Keys.Where(key =>
                    originalInventory.AppliedRewardClaims.Contains(key)
                    && originalCharacter.AppliedRewardClaims.Contains(key)).ToList())
                {
                    stagedInventory.ChatEmojiRewardPlans.Remove(key);
                    inventoryDirty = true;
                }
                RewardApplicationResult result = new();
                foreach (RewardGrant grant in grants)
                {
                    bool inventoryClaimed = stagedInventory.AppliedRewardClaims.Contains(
                        grant.ClaimKey,
                        StringComparer.Ordinal);
                    bool characterClaimed = stagedCharacter.AppliedRewardClaims.Contains(
                        grant.ClaimKey,
                        StringComparer.Ordinal);

                    RewardApplicationResult grantResult = new();
                    if (grant.Costs is not null)
                    {
                        foreach ((int itemId, int count) in grant.Costs)
                        {
                            if (!inventoryClaimed)
                            {
                                long? recycleTime = grant.CostRecycleTimes is not null
                                    && grant.CostRecycleTimes.TryGetValue(itemId, out long requestedRecycleTime)
                                    && requestedRecycleTime > 0
                                        ? requestedRecycleTime
                                        : null;
                                long available = recycleTime.HasValue && Inventory.IsBatchTimelinessItem(itemId)
                                    ? stagedInventory.BatchCountForRecovery(itemId, recycleTime.Value)
                                    : stagedInventory.SpendableCount(itemId);
                                if (available < count)
                                    throw new InvalidOperationException($"Insufficient item {itemId} for reward claim {grant.ClaimKey}.");
                                EnsureStagedItemCloned(stagedInventory, itemId, blackCardFamily: true, ref clonedItemIndices);
                                foreach (Item changed in stagedInventory.Spend(itemId, count, recycleTime))
                                    if (grantResult.ItemData.ItemDataList.All(entry => entry.Id != changed.Id))
                                        grantResult.ItemData.ItemDataList.Add(changed);
                            }
                            else
                            {
                                foreach (Item item in stagedInventory.SpendableStacks(itemId))
                                    if (grantResult.ItemData.ItemDataList.All(entry => entry.Id != item.Id))
                                        grantResult.ItemData.ItemDataList.Add(item);
                            }
                        }
                    }
                    List<Reward> prepared = PrepareRewards(grant.Goods, session, grantResult);
                    if (prepared.Count != grant.Goods.Count)
                        throw new InvalidDataException(
                            $"Reward claim {grant.ClaimKey} contains an unsupported reward type.");
                    foreach (Reward nameplate in prepared.Where(reward => reward.Type == RewardType.Nameplate))
                    {
                        if (!stagedInventory.RewardClaimTimes.TryGetValue(grant.ClaimKey, out long grantTime))
                        {
                            grantTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                            stagedInventory.RewardClaimTimes.Add(grant.ClaimKey, grantTime);
                            inventoryDirty = true;
                        }
                        nameplate.NameplateGrantTime = grantTime;
                    }
                    foreach (Reward chatBoard in prepared.Where(reward => reward.Type == RewardType.ChatBoard))
                    {
                        if (!stagedInventory.RewardClaimTimes.TryGetValue(grant.ClaimKey, out long grantTime))
                        {
                            grantTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                            stagedInventory.RewardClaimTimes.Add(grant.ClaimKey, grantTime);
                            inventoryDirty = true;
                        }
                        chatBoard.ChatBoardGrantTime = grantTime;
                    }
                    List<Reward> emojiRewards = prepared.Where(reward => reward.Type == RewardType.ChatEmoji).ToList();
                    if (emojiRewards.Count > 0 && (!inventoryClaimed || !characterClaimed))
                    {
                        if (!stagedInventory.ChatEmojiRewardPlans.TryGetValue(grant.ClaimKey, out var emojiPlan))
                        {
                            long grantTime = stagedInventory.RewardClaimTimes.GetValueOrDefault(
                                grant.ClaimKey, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                            emojiPlan = PlanChatEmojiRewards(emojiRewards, stagedCharacter, grantTime);
                            stagedInventory.ChatEmojiRewardPlans.Add(grant.ClaimKey, emojiPlan);
                            stagedInventory.RewardClaimTimes.TryAdd(grant.ClaimKey, grantTime);
                            inventoryDirty = true;
                        }
                        if (emojiPlan.Count != emojiRewards.Count)
                            throw new InvalidDataException("Chat emoji receipt does not match reward goods.");
                        for (int index = 0; index < emojiRewards.Count; index++)
                        {
                            if (emojiPlan[index].Id != emojiRewards[index].Id)
                                throw new InvalidDataException("Chat emoji receipt does not match reward ID.");
                            emojiRewards[index].EmojiOutcome = emojiPlan[index];
                        }
                    }
                    result.RewardGoods.AddRange(grantResult.RewardGoods);

                    foreach (Reward reward in prepared.Where(reward =>
                                 (inventoryClaimed && IsInventoryDocumentReward(reward))
                                 || (characterClaimed && IsCharacterDocumentReward(reward))))
                    {
                        AddCurrentStatePush(reward, session, grantResult);
                    }
                    List<Reward> resolved = ResolveRewards(prepared.Where(reward =>
                        reward.Type != RewardType.ChatEmoji || !inventoryClaimed || !characterClaimed), session);
                    result.ResolvedRewards.AddRange(resolved);
                    foreach (Reward reward in resolved.Where(reward =>
                                 (inventoryClaimed && (IsInventoryDocumentReward(reward)
                                     || reward.Type is RewardType.RelinkItem
                                         or RewardType.BigWorldMainlineItem
                                         or RewardType.CommanderItem))
                                 || (characterClaimed && IsCharacterDocumentReward(reward))))
                    {
                        AddCurrentStatePush(reward, session, grantResult);
                    }
                    bool ticketNotClaimed = resolved.Any(reward => reward.Type == RewardType.DrawTicket)
                        && !(session.player.DrawState?.FreeTicketRewardClaims?.Contains(grant.ClaimKey) == true);
                    // SkyTower balances live on Player; the claim receipt lands atomically with that save.
                    bool skyTowerNotClaimed = resolved.Any(reward => reward.Type == RewardType.SkyTower)
                        && !session.player.SkyTower.AppliedRewardClaims.Contains(grant.ClaimKey);
                    // Chat board ownership lives on Player; the claim receipt lands atomically with that save.
                    bool chatBoardNotClaimed = resolved.Any(reward => reward.Type == RewardType.ChatBoard)
                        && session.player.ChatBoardRewardClaims?.Contains(grant.ClaimKey) != true;
                    if (!chatBoardNotClaimed)
                    {
                        // Claimed retry: replay committed ownership so a lost response cannot leave the client stale.
                        foreach (Reward reward in resolved.Where(reward => reward.Type == RewardType.ChatBoard))
                            AddCurrentStatePush(reward, session, grantResult);
                    }
                    // Older Nameplate claims recorded receipts while their grant branch was a no-op.
                    bool missingNameplates = resolved.Any(reward => reward.Type == RewardType.Nameplate
                        && !stagedCharacter.Nameplates.Any(value =>
                            Character.GetNameplateConfig(value.Id)?.Group == Character.GetNameplateConfig(reward.Id)?.Group));
                    characterDirty |= missingNameplates;
                    if (!inventoryClaimed)
                    {
                        foreach (Reward reward in resolved)
                        {
                            if (reward.Type == RewardType.Item)
                                EnsureStagedItemCloned(stagedInventory, reward.Id, blackCardFamily: false, ref clonedItemIndices);
                        }
                    }
                    ApplyResolvedRewards(
                        resolved.Where(reward =>
                            (!inventoryClaimed && IsInventoryDocumentReward(reward))
                            || (!characterClaimed && IsCharacterDocumentReward(reward))
                            || (missingNameplates && reward.Type == RewardType.Nameplate
                                && !stagedCharacter.Nameplates.Any(value =>
                                    Character.GetNameplateConfig(value.Id)?.Group == Character.GetNameplateConfig(reward.Id)?.Group))
                            // A character receipt cannot prove the later player-owned entitlement save succeeded.
                            || (reward.Type == RewardType.HeadPortrait
                                && !session.player.HeadPortraits.Any(head => head.Id == reward.Id))
                            // Background ownership lives on Player; re-grant until that save is proven.
                            || (reward.Type == RewardType.Background
                                && session.player.OwnedBackgroundIds?.Contains(reward.Id) != true)
                            // Main UI skin ownership lives on Player; re-grant until that save is proven.
                            || (reward.Type == RewardType.MainUiSkin
                                && session.player.OwnedMainUiSkinIds?.Contains(reward.Id) != true)
                            // Chat board ownership lives on Player; re-grant until that claim save is proven.
                            || (chatBoardNotClaimed && reward.Type == RewardType.ChatBoard)
                            || (ticketNotClaimed && reward.Type == RewardType.DrawTicket)
                            || (skyTowerNotClaimed && reward.Type == RewardType.SkyTower)
                            || (!inventoryClaimed && reward.Type is RewardType.RelinkItem
                                or RewardType.BigWorldMainlineItem
                                or RewardType.CommanderItem)),
                        session,
                        grantResult,
                        v70Tx);
                    if (ticketNotClaimed)
                    {
                        (session.player.DrawState ??= new PlayerDrawState()).FreeTicketRewardClaims.Add(grant.ClaimKey);
                        grantResult.DrawTicketChanged = true;
                    }
                    if (skyTowerNotClaimed)
                        session.player.SkyTower.AppliedRewardClaims.Add(grant.ClaimKey);
                    if (chatBoardNotClaimed)
                    {
                        (session.player.ChatBoardRewardClaims ??= []).Add(grant.ClaimKey);
                        grantResult.ChatBoardChanged = true;
                    }
                    result.AddPushes(grantResult);

                    if (!inventoryClaimed)
                    {
                        stagedInventory.AppliedRewardClaims.Add(grant.ClaimKey);
                        if (grant.EventCause.HasValue)
                            stagedInventory.RewardClaimTimes.TryAdd(grant.ClaimKey, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                        inventoryDirty = true;
                    }
                    if (!characterClaimed)
                    {
                        stagedCharacter.AppliedRewardClaims.Add(grant.ClaimKey);
                        characterDirty = true;
                    }
                    if (grant.EventCause is int eventCause
                        && stagedInventory.RewardClaimTimes.TryGetValue(grant.ClaimKey, out long grantedAt))
                    {
                        Game.WheelchairManualGuideManager.RecordReward(session, grant.ClaimKey, eventCause,
                            grant.Goods, DateTimeOffset.FromUnixTimeSeconds(grantedAt));
                    }
                }

                if (inventoryDirty)
                {
                    stagedInventory.SaveChecked();
                    inventoryPersisted = true;
                }
                if (characterDirty)
                {
                    stagedCharacter.SaveChecked();
                    characterPersisted = true;
                }
                playerDirty = result.DormFurnitureChanged
                    || result.ChatBoardChanged
                    || result.GatherRewardIds.Count > 0
                    || result.DrawTicketChanged
                    || result.SkyTowerChanged
                    || v70Tx.RelinkDirty
                    || (originalHeadPortraits is not null && session.player.HeadPortraits.Count != originalHeadPortraits.Count)
                    || (hasBackgrounds && (session.player.OwnedBackgroundIds?.Count ?? 0) != (originalBackgrounds?.Count ?? 0))
                    || (hasMainUiSkins && (session.player.OwnedMainUiSkinIds?.Count ?? 0) != (originalMainUiSkins?.Count ?? 0))
                    || !ReferenceEquals(session.player.WheelchairManualGuideRewardReceipts, originalGuideReceipts);
                if (playerDirty)
                {
                    session.player.SaveChecked();
                    playerPersisted = true;
                }
                if (v70Tx.MainlineDirty && v70Tx.StagedMainline is not null)
                    v70Tx.StagedMainline.Save();
                if (v70Tx.CommanderDirty && v70Tx.StagedCommander is not null)
                    v70Tx.StagedCommander.Save();


                CopyInventory(originalInventory, stagedInventory);
                result.ManualGuideChanged = grants.Any(grant => grant.EventCause.HasValue
                    && stagedInventory.RewardClaimTimes.ContainsKey(grant.ClaimKey));
                if (!ReferenceEquals(originalCharacter, stagedCharacter))
                    CopyCharacter(originalCharacter, stagedCharacter);
                return result;
            }
            catch
            {
                if (inventoryPersisted)
                    CopyInventory(originalInventory, stagedInventory);
                if (characterPersisted && !ReferenceEquals(originalCharacter, stagedCharacter))
                    CopyCharacter(originalCharacter, stagedCharacter);
                if (!playerPersisted)
                {
                    // Chat board ownership lives on Player, so a failed Player write is uncertain: the
                    // replacement may have landed before the exception. The durable document settles
                    // which happened, so a later Player save can neither drop a landed grant nor replay
                    // one that never landed.
                    Player? committed = originalChatBoards is not null && playerDirty
                        ? Player.TryFromPlayerId(session.player.PlayerData.Id)
                        : null;
                    if (originalHeadPortraits is not null)
                        session.player.HeadPortraits = originalHeadPortraits;
                    if (hasBackgrounds)
                        session.player.OwnedBackgroundIds = originalBackgrounds ?? [];
                    if (hasMainUiSkins)
                        session.player.OwnedMainUiSkinIds = originalMainUiSkins ?? [];
                    if (originalChatBoards is not null)
                    {
                        if (committed is not null)
                        {
                            session.player.UnlockedChatBoards = committed.UnlockedChatBoards ?? [];
                            session.player.ChatBoardRewardClaims = committed.ChatBoardRewardClaims ?? [];
                        }
                        else if (playerDirty)
                        {
                            // A failed read and a missing document are the same answer here: unresolved, so
                            // the in-memory player may disagree with the durable one. Close the transport
                            // without persisting it. The attempted ownership stays because it is a pure
                            // function of the durable inventory claim clock, so even a session that cannot
                            // be closed converges on its next write instead of losing a landed grant.
                            session.log.Warn(
                                $"Chat board ownership for player {session.player.PlayerData.Id} could not be reconciled after a failed save; closing the session without persisting it.");
                            session.DisconnectProtocol(persistState: false);
                        }
                        else
                        {
                            session.player.UnlockedChatBoards = originalChatBoards;
                            session.player.ChatBoardRewardClaims = originalChatBoardClaims ?? [];
                        }
                    }
                    if (originalGatherRewards is not null)
                        session.player.GatherRewards = originalGatherRewards;
                    if (originalDrawState is not null)
                        session.player.DrawState = originalDrawState;
                    if (originalSkyTower is not null)
                        session.player.SkyTower = originalSkyTower;
                    session.player.WheelchairManualGuideRewardReceipts = originalGuideReceipts;
                    if (originalDorm is not null)
                        session.player.Dorm = originalDorm;
                    if (originalRelinkItems is not null)
                        DlcRelinkModule.RestoreRelinkItems(session.player, originalRelinkItems);
                }
                throw;
            }
            finally
            {
                session.inventory = originalInventory;
                session.character = originalCharacter;
            }
        }

        private static List<Reward> PrepareRewards(
            IEnumerable<RewardGoodsTable> rewardGoods,
            Session session,
            RewardApplicationResult result)
        {
            List<Reward> rewards = [];
            foreach (RewardGoodsTable row in rewardGoods)
            {
                RewardType? rewardType = GetRewardType(row);
                if (rewardType is null)
                {
                    session.log.Error(
                        $"Could not get reward type for template id {row.TemplateId} or id {row.Id}");
                    continue;
                }

                result.RewardGoods.Add(new RewardGoods
                {
                    Id = row.Id,
                    TemplateId = row.TemplateId,
                    Count = row.Count,
                    RewardType = (int)rewardType
                });
                rewards.Add(new Reward
                {
                    Id = row.TemplateId,
                    Count = row.Count,
                    Type = rewardType.Value
                });
            }
            return rewards;
        }
        private static bool IsInventoryDocumentReward(Reward reward) =>
            reward.Type == RewardType.Item;

        private static bool IsCharacterDocumentReward(Reward reward) =>
            reward.Type is RewardType.Character
                or RewardType.Equip
                or RewardType.Partner
                or RewardType.Fashion
                or RewardType.WeaponFashion
                or RewardType.FashionColor
                or RewardType.Furniture
                or RewardType.HeadPortrait
                or RewardType.ChatEmoji
                or RewardType.Nameplate
                or RewardType.Collection;

        private static List<ChatEmojiRewardOutcome> PlanChatEmojiRewards(
            IReadOnlyList<Reward> rewards, Character character, long now, Dictionary<int, long>? owned = null)
        {
            owned ??= character.ChatEmojis.ToDictionary(emoji => emoji.Id, emoji => emoji.EndTime);
            List<ChatEmojiRewardOutcome> outcomes = [];
            foreach (Reward reward in rewards)
            {
                var config = Character.GetChatEmojiConfig(reward.Id);
                if (config is null || reward.Count <= 0)
                    throw new InvalidDataException($"Invalid chat emoji reward {reward.Id}.");
                ChatEmojiRewardOutcome outcome = new() { Id = reward.Id };
                int duplicateCount = 0;
                switch (config.TimeLimitType)
                {
                    case 1:
                        duplicateCount = owned.ContainsKey(reward.Id) || Convert.ToInt32(config.IsFree) == 1
                            ? reward.Count : reward.Count - 1;
                        break;
                    case 2:
                        long duration = Convert.ToInt64(config.Duration);
                        if (duration <= 0) throw new InvalidDataException($"Invalid emoji duration {reward.Id}.");
                        // Approved local policy: stack duration from the later of grant time and active expiry.
                        outcome.EndTime = checked(Math.Max(now, owned.GetValueOrDefault(reward.Id)) + duration * reward.Count);
                        break;
                    default:
                        // EN currently ships only permanent and duration-based emoji rows.
                        throw new InvalidDataException($"Unsupported emoji time limit {reward.Id}.");
                }
                if (outcome.EndTime > int.MaxValue)
                    throw new InvalidDataException($"Emoji expiry exceeds client timestamp range {reward.Id}.");
                if (duplicateCount > 0)
                {
                    outcome.ConvertItemId = Convert.ToInt32(config.ConvertItemId);
                    outcome.ConvertItemCount = checked(Convert.ToInt32(config.ConvertItemCount) * duplicateCount);
                    if (outcome.ConvertItemCount <= 0 || !Inventory.IsValidClientItemId(outcome.ConvertItemId))
                        throw new InvalidDataException($"Invalid emoji conversion {reward.Id}.");
                }
                owned[reward.Id] = outcome.EndTime;
                outcomes.Add(outcome);
            }
            return outcomes;
        }

        private static void AddChatEmojiPush(int id, Character character, RewardApplicationResult result)
        {
            OwnedChatEmoji? emoji = character.ChatEmojis.FirstOrDefault(value => value.Id == id);
            if (emoji is null || (emoji.EndTime != 0 && emoji.EndTime <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                return;
            var existing = result.Emojis.FirstOrDefault(value => value.Id == (uint)id);
            if (existing is null)
                result.Emojis.Add(new() { Id = checked((uint)id), EndTime = checked((int)emoji.EndTime) });
            else
                existing.EndTime = checked((int)emoji.EndTime);
        }

        private static void AddCurrentStatePush(
            Reward reward,
            Session session,
            RewardApplicationResult result)
        {
            switch (reward.Type)
            {
                case RewardType.ChatEmoji:
                    AddChatEmojiPush(reward.Id, session.character, result);
                    break;
                case RewardType.Nameplate:
                    NameplateData? nameplate = session.character.Nameplates.FirstOrDefault(value =>
                        Character.GetNameplateConfig(value.Id)?.Group == Character.GetNameplateConfig(reward.Id)?.Group);
                    if (nameplate is not null && result.Nameplates.All(value => value.Id != nameplate.Id))
                        result.Nameplates.Add(nameplate);
                    break;
                case RewardType.Item:
                    Item? item = session.inventory.Items.FirstOrDefault(entry => entry.Id == reward.Id);
                    if (item is not null
                        && result.ItemData.ItemDataList.All(entry => entry.Id != item.Id))
                        result.ItemData.ItemDataList.Add(item);
                    break;
                case RewardType.Character:
                    CharacterData? character = session.character.Characters
                        .FirstOrDefault(entry => entry.Id == (uint)reward.Id);
                    if (character is null)
                        break;
                    if (result.CharacterData.CharacterDataList.All(entry => entry.Id != character.Id))
                        result.CharacterData.CharacterDataList.Add(character);
                    FashionList? characterFashion = session.character.Fashions
                        .FirstOrDefault(entry => entry.Id == character.FashionId);
                    if (characterFashion is not null
                        && result.FashionData.FashionList.All(entry => entry.Id != characterFashion.Id))
                        result.FashionData.FashionList.Add(characterFashion);
                    foreach (EquipData equip in session.character.Equips.Where(
                                 entry => entry.CharacterId == character.Id))
                    {
                        if (result.EquipData.EquipDataList.All(entry => entry.Id != equip.Id))
                            result.EquipData.EquipDataList.Add(equip);
                    }
                    break;
                case RewardType.Equip:
                    foreach (EquipData equip in session.character.Equips.Where(
                                 entry => entry.TemplateId == (uint)reward.Id))
                    {
                        if (result.EquipData.EquipDataList.All(entry => entry.Id != equip.Id))
                            result.EquipData.EquipDataList.Add(equip);
                    }
                    break;
                case RewardType.Partner:
                    foreach (PartnerData partner in session.character.Partners.Where(entry => entry.TemplateId == reward.Id))
                    {
                        if (result.PartnerData.PartnerDataList.All(entry => entry.Id != partner.Id))
                        {
                            result.PartnerData.PartnerDataList.Add(partner);
                            result.PartnerData.OperateTypes.Add(1);
                        }
                    }
                    break;
                case RewardType.Fashion:
                    FashionList? fashion = session.character.Fashions
                        .FirstOrDefault(entry => entry.Id == reward.Id);
                    if (fashion is not null
                        && result.FashionData.FashionList.All(entry => entry.Id != fashion.Id))
                        result.FashionData.FashionList.Add(fashion);
                    FashionTable? fashionTable = TableReaderV2.Parse<FashionTable>()
                        .FirstOrDefault(entry => entry.Id == reward.Id);
                    AddCurrentHeadPortraitPush(fashionTable?.GiftId ?? 0, session, result);
                    break;
                case RewardType.HeadPortrait:
                    AddCurrentHeadPortraitPush(reward.Id, session, result);
                    break;
                case RewardType.FashionColor:
                    AddOwnedFashionColorPush(reward.Id, session.character, result.FashionData);
                    break;
                case RewardType.WeaponFashion:
                    WeaponFashionData? weaponFashion = session.character.WeaponFashions
                        .FirstOrDefault(entry => entry.Id == reward.Id);
                    if (weaponFashion is not null
                        && result.WeaponFashionData.WeaponFashionDataList.All(
                            entry => entry.Id != weaponFashion.Id))
                        result.WeaponFashionData.WeaponFashionDataList.Add(weaponFashion);
                    break;
                case RewardType.ChatBoard:
                    ChatBoardUnlockState? chatBoard = (session.player.UnlockedChatBoards ?? [])
                        .FirstOrDefault(unlock => unlock.Id == reward.Id);
                    if (chatBoard is not null && result.ChatBoards.All(entry => entry.Id != chatBoard.Id))
                    {
                        result.ChatBoards.Add(new NotifyChatBoardInfo.NotifyChatBoardInfoChatBoard
                        {
                            Id = chatBoard.Id,
                            GetTime = chatBoard.GetTime,
                            EndTime = chatBoard.EndTime
                        });
                    }
                    break;
                case RewardType.Collection:
                    NotifyScoreTitleData.NotifyScoreTitleDataTitleInfo? title = session.character.ScoreTitles
                        .FirstOrDefault(entry => entry.Id == (uint)reward.Id);
                    if (title is not null && result.ScoreTitleData.Titles.All(entry => entry.Id != title.Id))
                        result.ScoreTitleData.Titles.Add(title);
                    break;
                case RewardType.MainUiSkin:
                    if (session.player.OwnedMainUiSkinIds?.Contains(reward.Id) == true
                        && !result.MainUiSkinIds.Contains(reward.Id))
                        result.MainUiSkinIds.Add(reward.Id);
                    break;
                case RewardType.RelinkItem:
                    if (session.player.DlcRelink is { } relinkState
                        && relinkState.RelinkItems.TryGetValue(reward.Id, out int relinkCount))
                        result.RelinkItems[reward.Id] = relinkCount;
                    break;
                case RewardType.BigWorldMainlineItem:
                    // Mainline bag items have no standalone push; balances sync via NotifyLogin / Mainline RPCs.
                    break;
                case RewardType.CommanderItem:
                    if (result.CommanderLevelUpdates.Count == 0
                        && AscNet.Common.Database.Models.CommanderData.TryFromPlayerId(session.player.PlayerData.Id) is { } commanderData)
                        result.CommanderLevelUpdates.Add(CommanderModule.BuildCurrentLevelUpdate(commanderData));
                    break;
            }
        }
        private static void AddCurrentHeadPortraitPush(
            int headPortraitId,
            Session session,
            RewardApplicationResult result)
        {
            UnlockHeadPortraitReward(headPortraitId, session, result.HeadPortraitData.Heads);
            HeadPortraitList? head = session.player.HeadPortraits
                .FirstOrDefault(entry => entry.Id == headPortraitId);
            if (head is not null
                && result.HeadPortraitData.Heads.All(entry => entry.Id != head.Id))
            {
                result.HeadPortraitData.Heads.Add(head);
            }
        }


        private static Inventory CreateStagedInventory(
            Inventory original,
            bool mayMutateItems,
            bool mayMutateEmojiPlans)
        {
            return new Inventory
            {
                Id = original.Id,
                Uid = original.Uid,
                Items = mayMutateItems ? [..(original.Items ?? [])] : (original.Items ?? []),
                AppliedRewardClaims = [..(original.AppliedRewardClaims ?? [])],
                RewardClaimTimes = original.RewardClaimTimes is not null
                    ? new Dictionary<string, long>(original.RewardClaimTimes)
                    : new(),
                SpentTotals = mayMutateItems
                    ? new Dictionary<string, long>(original.SpentTotals ?? new())
                    : (original.SpentTotals ?? new()),
                ItemRecycleBatches = mayMutateItems
                    ? original.CloneRecycleBatches()
                    : (original.ItemRecycleBatches ?? new()),
                ChatEmojiRewardPlans = mayMutateEmojiPlans
                    ? new Dictionary<string, List<ChatEmojiRewardOutcome>>(original.ChatEmojiRewardPlans ?? [])
                    : (original.ChatEmojiRewardPlans ?? []),
                TransfiniteReceipts = original.TransfiniteReceipts ?? []
            };
        }

        private static void EnsureStagedItemCloned(
            Inventory staged,
            int itemId,
            bool blackCardFamily,
            ref HashSet<int>? clonedIndices)
        {
            bool isBlackCard = blackCardFamily && Inventory.IsBlackCard(itemId);
            List<Item> items = staged.Items;
            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (isBlackCard ? Inventory.IsBlackCard(item.Id) : item.Id == itemId)
                {
                    clonedIndices ??= [];
                    if (clonedIndices.Add(i))
                        items[i] = CloneItem(item);
                    if (!blackCardFamily)
                        break;
                }
            }
        }

        private static Item CloneItem(Item item) => new()
        {
            Id = item.Id,
            Count = item.Count,
            BuyTimes = item.BuyTimes,
            TotalBuyTimes = item.TotalBuyTimes,
            LastBuyTime = item.LastBuyTime,
            RefreshTime = item.RefreshTime,
            CreateTime = item.CreateTime
        };

        private static Character CreateStagedCharacter(
            Character original,
            bool cloneCharacters,
            bool cloneEquips,
            bool cloneFashions,
            bool cloneWeaponFashions,
            bool cloneFashionColors,
            bool clonePartners,
            bool cloneScoreTitles,
            bool cloneChatEmojis,
            bool cloneNameplates)
        {
            return new Character
            {
                Id = original.Id,
                Uid = original.Uid,
                Characters = cloneCharacters ? [..(original.Characters ?? [])] : (original.Characters ?? []),
                Equips = cloneEquips ? [..(original.Equips ?? [])] : (original.Equips ?? []),
                Fashions = cloneFashions
                    ? (original.Fashions ?? []).Select(f => new FashionList
                    {
                        Id = f.Id,
                        IsLock = f.IsLock,
                        IsRandom = f.IsRandom,
                        WeaponFashionId = f.WeaponFashionId,
                        ColorId = f.ColorId
                    }).ToList()
                    : (original.Fashions ?? []),
                WeaponFashions = cloneWeaponFashions
                    ? (original.WeaponFashions ?? []).Select(wf => new WeaponFashionData
                    {
                        Id = wf.Id,
                        ExpireTime = wf.ExpireTime,
                        UseCharacterList = wf.UseCharacterList
                    }).ToList()
                    : (original.WeaponFashions ?? []),
                Partners = clonePartners ? [..(original.Partners ?? [])] : (original.Partners ?? []),
                AppliedRewardClaims = [..(original.AppliedRewardClaims ?? [])],
                FashionColors = cloneFashionColors
                    ? (original.FashionColors ?? []).ToDictionary(kv => kv.Key, kv => new List<int>(kv.Value))
                    : (original.FashionColors ?? []),
                ScoreTitles = cloneScoreTitles
                    ? (original.ScoreTitles ?? []).Select(t => new NotifyScoreTitleData.NotifyScoreTitleDataTitleInfo
                    {
                        Id = t.Id,
                        Quality = t.Quality,
                        Score = t.Score,
                        Time = t.Time,
                        WallId = t.WallId,
                        ExpandInfo = t.ExpandInfo
                    }).ToList()
                    : (original.ScoreTitles ?? []),
                ChatEmojis = cloneChatEmojis
                    ? (original.ChatEmojis ?? []).Select(e => new OwnedChatEmoji
                    {
                        Id = e.Id,
                        EndTime = e.EndTime
                    }).ToList()
                    : (original.ChatEmojis ?? []),
                Nameplates = cloneNameplates
                    ? (original.Nameplates ?? []).Select(n => new NameplateData
                    {
                        Id = n.Id,
                        Exp = n.Exp,
                        EndTime = n.EndTime,
                        GetTime = n.GetTime
                    }).ToList()
                    : (original.Nameplates ?? []),
                CurrentWearNameplate = original.CurrentWearNameplate,
                TeamRecommendTargets = original.TeamRecommendTargets ?? [],
                TeamRecommendFinishEvents = original.TeamRecommendFinishEvents ?? []
            };
        }

        private static void CopyInventory(Inventory target, Inventory source)
        {
            target.Id = source.Id;
            target.Uid = source.Uid;
            target.Items = source.Items;
            target.AppliedRewardClaims = source.AppliedRewardClaims;
            target.RewardClaimTimes = source.RewardClaimTimes;
            target.SpentTotals = source.SpentTotals;
            target.ItemRecycleBatches = source.ItemRecycleBatches;
            target.ChatEmojiRewardPlans = source.ChatEmojiRewardPlans;
        }

        private static void CopyCharacter(Character target, Character source)
        {
            target.Id = source.Id;
            target.Uid = source.Uid;
            target.Characters = source.Characters;
            target.Equips = source.Equips;
            target.Fashions = source.Fashions;
            target.WeaponFashions = source.WeaponFashions;
            target.Partners = source.Partners;
            target.AppliedRewardClaims = source.AppliedRewardClaims;
            target.FashionColors = source.FashionColors;
            target.ScoreTitles = source.ScoreTitles;
            target.ChatEmojis = source.ChatEmojis;
            target.Nameplates = source.Nameplates;
            target.CurrentWearNameplate = source.CurrentWearNameplate;
        }

        private static void ApplyRewards(
            IEnumerable<Reward> rewards,
            Session session,
            RewardApplicationResult result)
        {
            ApplyResolvedRewards(ResolveRewards(rewards, session), session, result);
        }

        private sealed class TransactionalV70State
        {
            public bool RelinkDirty;
            public BigWorldMainlineData? StagedMainline;
            public BigWorldMainlineData? MainlineSnapshot;
            public bool MainlineDirty;
            public AscNet.Common.Database.Models.CommanderData? StagedCommander;
            public AscNet.Common.Database.Models.CommanderData? CommanderSnapshot;
            public bool CommanderDirty;
        }

        private static void ApplyResolvedRewards(
            IEnumerable<Reward> rewards,
            Session session,
            RewardApplicationResult result,
            TransactionalV70State? v70Tx = null)
        {
            List<Reward> resolved = rewards.ToList();
            PlayerDormState? dorm = resolved.Any(reward => reward.Type == RewardType.Furniture)
                ? BsonSerializer.Deserialize<PlayerDormState>(session.player.Dorm.ToBson())
                : null;
            try
            {
                foreach (Reward reward in resolved)
                {
                    HandleReward(
                        reward,
                        session,
                        result,
                        result.ItemData.ItemDataList,
                        result.CharacterData.CharacterDataList,
                        result.FashionData,
                        result.EquipData.EquipDataList,
                        result.WeaponFashionData.WeaponFashionDataList,
                        result.HeadPortraitData.Heads,
                        v70Tx);
                }
            }
            catch
            {
                if (dorm is not null) session.player.Dorm = dorm;
                throw;
            }
        }


        public static List<Reward> ResolveRewards(IEnumerable<Reward> rewards, Session session)
        {
            List<Reward> resolvedRewards = [];
            HashSet<int> ownedCharacterIds = session.character.Characters.Select(x => (int)x.Id).ToHashSet();
            HashSet<int>? ownedMainUiSkinIds = null;
            Dictionary<int, long>? plannedEmojiOwnership = null;
            foreach (Reward reward in rewards)
            {
                if (reward.Type == RewardType.ChatEmoji && reward.EmojiOutcome is null)
                {
                    plannedEmojiOwnership ??= session.character.ChatEmojis.ToDictionary(emoji => emoji.Id, emoji => emoji.EndTime);
                    reward.EmojiOutcome = PlanChatEmojiRewards([reward], session.character,
                        DateTimeOffset.UtcNow.ToUnixTimeSeconds(), plannedEmojiOwnership)[0];
                }
                List<Reward> resolved = ResolveReward(reward, session, ownedCharacterIds, ref ownedMainUiSkinIds).ToList();
                resolvedRewards.AddRange(resolved);
                if (resolved.Count == 1 && resolved[0].Type == RewardType.Character)
                    ownedCharacterIds.Add(resolved[0].Id);
            }

            return resolvedRewards;
        }

        private static IEnumerable<Reward> ResolveReward(
            Reward reward,
            Session session,
            HashSet<int> ownedCharacterIds,
            ref HashSet<int>? ownedMainUiSkinIds)
        {
            switch (reward.Type)
            {
                case RewardType.ChatEmoji:
                    ChatEmojiRewardOutcome outcome = reward.EmojiOutcome
                        ?? throw new InvalidDataException("Chat emoji reward has no planned outcome.");
                    if (outcome.ConvertItemCount > 0)
                        return [reward, new Reward { Id = outcome.ConvertItemId, Count = outcome.ConvertItemCount,
                            Type = RewardType.Item, ConvertFrom = reward.Id }];
                    break;
                case RewardType.MainUiSkin:
                    if (!TableReaderV2.GetOrBuildIndex<MainUiSkinTable, int>("Id", static x => x.Id)
                            .TryGetValue(reward.Id, out MainUiSkinTable? mainUiSkin))
                        break;
                    ownedMainUiSkinIds ??= MainUiSkinModule.BuildHaveMainUiSkinIds(session.player).ToHashSet();
                    int skinCount = Math.Max(1, reward.Count);
                    bool skinAlreadyOwned = ownedMainUiSkinIds.Contains(reward.Id);
                    int duplicateSkinCount = skinAlreadyOwned ? skinCount : skinCount - 1;
                    List<Reward> skinResolved = [];
                    if (!skinAlreadyOwned)
                    {
                        ownedMainUiSkinIds.Add(reward.Id);
                        skinResolved.Add(skinCount == 1
                            ? reward
                            : new Reward { Id = reward.Id, Count = 1, Type = RewardType.MainUiSkin });
                    }
                    if (duplicateSkinCount > 0
                        && mainUiSkin.ConvertItemId > 0
                        && mainUiSkin.ConvertItemCount > 0
                        && Inventory.IsValidClientItemId(mainUiSkin.ConvertItemId))
                    {
                        skinResolved.Add(new Reward
                        {
                            Id = mainUiSkin.ConvertItemId,
                            Count = checked(mainUiSkin.ConvertItemCount * duplicateSkinCount),
                            Type = RewardType.Item,
                            ConvertFrom = reward.Id
                        });
                    }
                    return skinResolved;
                case RewardType.Item:
                    TableReaderV2.GetOrBuildIndex<ItemTable, int>("Id", static x => x.Id).TryGetValue(reward.Id, out ItemTable? itemData);
                    if (itemData is not null)
                    {
                        if (itemData.ItemType == (int)ItemType.WeaponFashion)
                        {
                            return TryResolveWeaponFashionReward(itemData, out int weaponFashionId)
                                ? [new Reward
                                {
                                    Id = weaponFashionId,
                                    Count = 1,
                                    Type = RewardType.WeaponFashion,
                                }]
                                : [];
                        }
                        // Custom handler for some items that aren't meant to be in the inventory.
                        DropHandlerDelegate? dropHandler = DropsHandlerFactory.GetDropHandler(itemData.Id);
                        if (itemData.IsHidden() && dropHandler is not null)
                        {
                            return dropHandler.Invoke(session, reward.Count).Select(x => new Reward()
                            {
                                Id = x.TemplateId,
                                Count = x.Count,
                                Type = x.Type,
                                Level = x.Level,
                            });
                        }
                    }
                    break;
                case RewardType.Character:
                    if (ownedCharacterIds.Contains(reward.Id))
                    {
                        TableReaderV2.GetOrBuildIndex<CharacterTable, int>("Id", static x => x.Id).TryGetValue(reward.Id, out CharacterTable? characterData);
                        if (characterData == null) return [];

                        var decomposeCount = Character.GetMinCharacterFragment(reward.Id)?.DecomposeCount ?? 18;
                        if (!Inventory.IsValidClientItemId(characterData.ItemId))
                            return [];

                        return [new()
                        {
                            Id = characterData.ItemId,
                            Count = decomposeCount,
                            Type = RewardType.Item,
                            ConvertFrom = reward.Id,
                        }];
                    }
                    break;
            }

            return [reward];
        }

        internal static bool TryResolveWeaponFashionReward(int itemId, out int weaponFashionId)
        {
            TableReaderV2.GetOrBuildIndex<ItemTable, int>("Id", static x => x.Id).TryGetValue(itemId, out ItemTable? item);
            return TryResolveWeaponFashionReward(item, out weaponFashionId);
        }

        private static bool TryResolveWeaponFashionReward(ItemTable? item, out int weaponFashionId)
        {
            weaponFashionId = 0;
            if (item is null
                || item.ItemType != (int)ItemType.WeaponFashion
                || item.SubTypeParams.Count == 0
                || item.SubTypeParams[0] <= 0)
            {
                return false;
            }

            weaponFashionId = item.SubTypeParams[0];
            return true;
        }

        public static bool UnlockWeaponFashionReward(
            int weaponFashionId,
            Session session,
            List<WeaponFashionData>? weaponFashionDataList = null)
        {
            bool isCatalogWeaponFashion = TableReaderV2.Parse<ItemTable>()
                .Any(item => TryResolveWeaponFashionReward(item, out int mappedId)
                    && mappedId == weaponFashionId);
            if (!isCatalogWeaponFashion)
                return false;

            WeaponFashionData? existing = session.character.WeaponFashions
                .Find(x => x.Id == weaponFashionId);
            if (existing is null)
            {
                existing = new WeaponFashionData
                {
                    Id = weaponFashionId,
                    ExpireTime = 0,
                    UseCharacterList = []
                };
                session.character.WeaponFashions.Add(existing);
                weaponFashionDataList?.Add(existing);
                return true;
            }

            if (existing.ExpireTime == 0)
                return false;

            existing.ExpireTime = 0;
            weaponFashionDataList?.Add(existing);
            return true;
        }

        public static bool UnlockFashionReward(
            int fashionId,
            Session session,
            List<FashionList>? fashionList = null,
            List<HeadPortraitList>? headPortraits = null)
        {
            FashionTable? fashion = TableReaderV2.Parse<FashionTable>().Find(x => x.Id == fashionId);
            if (fashion is null)
                return false;

            FashionList? existingFashion = session.character.Fashions.Find(x => x.Id == fashionId);
            bool changed = existingFashion is null || existingFashion.IsLock;
            if (existingFashion is null)
            {
                existingFashion = new FashionList
                {
                    Id = fashionId,
                    IsLock = false
                };
                session.character.Fashions.Add(existingFashion);
            }
            else if (existingFashion.IsLock)
            {
                existingFashion.IsLock = false;
            }

            if (changed)
                fashionList?.Add(existingFashion);
            UnlockHeadPortraitReward(fashion.GiftId ?? 0, session, headPortraits);
            return changed;
        }

        // Shared chat-board grant: create a fresh unlock or extend a live timed one from the grant clock.
        public static bool UnlockChatBoardReward(
            int chatBoardId,
            Player player,
            long grantedAt,
            List<NotifyChatBoardInfo.NotifyChatBoardInfoChatBoard>? chatBoards = null)
        {
            if (!ChatBoards.Value.TryGetValue(chatBoardId, out ChatBoardTable? chatBoard))
                throw new InvalidDataException($"Invalid chat board reward {chatBoardId}.");

            player.UnlockedChatBoards ??= [];
            ChatBoardUnlockState? existing = player.UnlockedChatBoards.Find(unlock => unlock.Id == chatBoardId);
            bool changed = false;
            if (existing is null)
            {
                existing = new ChatBoardUnlockState
                {
                    Id = chatBoardId,
                    GetTime = grantedAt,
                    EndTime = chatBoard.Duration > 0 ? checked(grantedAt + chatBoard.Duration) : 0
                };
                player.UnlockedChatBoards.Add(existing);
                changed = true;
            }
            else if (existing.EndTime != 0 && chatBoard.Duration > 0)
            {
                existing.EndTime = checked(Math.Max(grantedAt, existing.EndTime) + chatBoard.Duration);
                changed = true;
            }
            if (chatBoards is not null && chatBoards.All(entry => entry.Id != chatBoardId))
            {
                chatBoards.Add(new NotifyChatBoardInfo.NotifyChatBoardInfoChatBoard
                {
                    Id = existing.Id,
                    GetTime = existing.GetTime,
                    EndTime = existing.EndTime
                });
            }
            return changed;
        }

        public static bool UnlockHeadPortraitReward(
            int headPortraitId,
            Session session,
            List<HeadPortraitList>? headPortraits = null)
        {
            if (headPortraitId <= 0
                || !TableReaderV2.Parse<HeadPortraitTable>().Any(row => row.Id == headPortraitId)
                || session.player.HeadPortraits.Any(head => head.Id == headPortraitId))
            {
                return false;
            }

            session.player.AddHead(headPortraitId);
            headPortraits?.Add(session.player.HeadPortraits[^1]);
            return true;
        }

        public static bool UnlockFashionColorReward(
            int colorId,
            Session session,
            FashionSyncNotify? fashionSync = null)
        {
            FashionColorTable? color = TableReaderV2.Parse<FashionColorTable>()
                .FirstOrDefault(row => row.Id == colorId);
            if (color is null)
                return false;

            session.character.FashionColors ??= [];
            if (!session.character.FashionColors.TryGetValue(
                    color.OriginalFashionId,
                    out List<int>? ownedColors))
            {
                ownedColors = [];
                session.character.FashionColors.Add(color.OriginalFashionId, ownedColors);
            }

            bool changed = !ownedColors.Contains(color.Id);
            if (changed)
                ownedColors.Add(color.Id);
            AddOwnedFashionColorPush(color.Id, session.character, fashionSync);
            return changed;
        }

        private static void AddOwnedFashionColorPush(
            int colorId,
            Character character,
            FashionSyncNotify? fashionSync)
        {
            if (fashionSync is null)
                return;

            FashionColorTable? color = TableReaderV2.Parse<FashionColorTable>()
                .FirstOrDefault(row => row.Id == colorId);
            if (color is null
                || character.FashionColors is null
                || !character.FashionColors.TryGetValue(
                    color.OriginalFashionId,
                    out List<int>? ownedColors)
                || !ownedColors.Contains(color.Id))
            {
                return;
            }

            if (!fashionSync.FashionColors.TryGetValue(
                    color.OriginalFashionId,
                    out List<int>? pushedColors))
            {
                pushedColors = [];
                fashionSync.FashionColors.Add(color.OriginalFashionId, pushedColors);
            }
            if (!pushedColors.Contains(color.Id))
                pushedColors.Add(color.Id);
        }

        private static void GrantScoreTitle(Reward reward, Session session, RewardApplicationResult result)
        {
            if (reward.Count <= 0 || !ScoreTitles.Value.TryGetValue(reward.Id, out ScoreTitleTable? config)
                || config.QualityConditions.Count != config.Qualities.Count)
                throw new InvalidDataException($"Invalid score title reward {reward.Id}.");

            session.character.ScoreTitles ??= [];
            NotifyScoreTitleData.NotifyScoreTitleDataTitleInfo? title = session.character.ScoreTitles
                .FirstOrDefault(entry => entry.Id == (uint)reward.Id);
            int score = checked((title?.Score ?? 0) + reward.Count);
            int quality = config.InitQuality;
            for (int i = 0; i < config.QualityConditions.Count; i++)
            {
                if (!ScoreTitleConditions.Value.TryGetValue(config.QualityConditions[i], out ConditionTable? condition)
                    || condition.Params.Count < 2 || condition.Params[0] != reward.Id)
                    throw new InvalidDataException($"Unsupported score title condition {config.QualityConditions[i]}.");
                if (score >= condition.Params[1])
                    quality = Math.Max(quality, config.Qualities[i]);
            }

            if (title is null)
            {
                title = new()
                {
                    Id = checked((uint)reward.Id),
                    Time = checked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                };
                session.character.ScoreTitles.Add(title);
            }
            title.Score = score;
            title.Quality = quality;
            if (result.ScoreTitleData.Titles.All(entry => entry.Id != title.Id))
                result.ScoreTitleData.Titles.Add(title);
        }


        private static void HandleReward(
            Reward reward,
            Session session,
            RewardApplicationResult result,
            List<Item> itemDataList,
            List<CharacterData> characterDataList,
            FashionSyncNotify fashionData,
            List<EquipData> equipDataList,
            List<WeaponFashionData> weaponFashionDataList,
            List<HeadPortraitList> headPortraits,
            TransactionalV70State? v70Tx = null
        ) {
            switch (reward.Type)
            {
                case RewardType.Item:
                    itemDataList.Add(session.inventory.Do(reward.Id, reward.Count));
                    break;
                case RewardType.Character:
                    var characterRet = session.character.AddCharacter((uint)reward.Id, level: reward.Level);
                    characterDataList.Add(characterRet.Character);
                    fashionData.FashionList.Add(characterRet.Fashion);
                    if (characterRet.Equip is not null)
                        equipDataList.Add(characterRet.Equip);
                    ExhibitionRewardTable? baselineReward = TableReaderV2.Parse<ExhibitionRewardTable>()
                        .FirstOrDefault(row => row.CharacterId == reward.Id
                            && row.LevelId == 1
                            && row.ConditionIds.Count == 0);
                    if (baselineReward is not null && session.player.AddGatherReward(baselineReward.Id))
                        result.GatherRewardIds.Add(baselineReward.Id);
                    break;
                case RewardType.Equip:
                    for (int copy = 0; copy < Math.Max(1, reward.Count); copy++)
                    {
                        EquipData? equip = session.character.AddEquip((uint)reward.Id, level: reward.Level);
                        if (equip is null)
                            break;
                        equip.IsRecycle = reward.IsRecycle;
                        equipDataList.Add(reward.NotifyAsRecycle
                            ? CloneEquipForNotification(equip, isRecycle: true)
                            : equip);
                    }
                    break;
                case RewardType.Fashion:
                    UnlockFashionReward(reward.Id, session, fashionData.FashionList, headPortraits);
                    break;
                case RewardType.BaseEquip:
                    break;
                case RewardType.Furniture:
                    if (!DormModule.TryGrantFurnitureReward(session, reward.Id, reward.Count))
                        throw new InvalidDataException($"Invalid furniture reward {reward.Id}.");
                    result.DormFurnitureChanged = true;
                    break;
                case RewardType.HeadPortrait:
                    UnlockHeadPortraitReward(reward.Id, session, headPortraits);
                    break;
                case RewardType.DormCharacter:
                    break;
                case RewardType.ChatEmoji:
                    ChatEmojiRewardOutcome emojiOutcome = reward.EmojiOutcome
                        ?? throw new InvalidDataException("Chat emoji reward has no planned outcome.");
                    OwnedChatEmoji? ownedEmoji = session.character.ChatEmojis.FirstOrDefault(emoji => emoji.Id == reward.Id);
                    if (ownedEmoji is null)
                        session.character.ChatEmojis.Add(new OwnedChatEmoji { Id = reward.Id, EndTime = emojiOutcome.EndTime });
                    else
                        ownedEmoji.EndTime = emojiOutcome.EndTime;
                    AddChatEmojiPush(reward.Id, session.character, result);
                    break;
                case RewardType.WeaponFashion:
                    UnlockWeaponFashionReward(reward.Id, session, weaponFashionDataList);
                    break;
                case RewardType.ChatBoard:
                    if (UnlockChatBoardReward(reward.Id, session.player,
                        reward.ChatBoardGrantTime ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), result.ChatBoards))
                        result.ChatBoardChanged = true;
                    break;
                case RewardType.FashionColor:
                    UnlockFashionColorReward(reward.Id, session, fashionData);
                    break;
                case RewardType.Collection:
                    GrantScoreTitle(reward, session, result);
                    break;
                case RewardType.Background:
                    if (reward.Id <= 0 || !TableReaderV2.Parse<BackgroundTable>().Any(row => row.Id == reward.Id))
                        throw new InvalidDataException($"Invalid background reward {reward.Id}.");
                    session.player.OwnedBackgroundIds ??= [];
                    if (!session.player.OwnedBackgroundIds.Contains(reward.Id))
                    {
                        session.player.OwnedBackgroundIds.Add(reward.Id);
                        if (!result.BackgroundIds.Contains(reward.Id))
                            result.BackgroundIds.Add(reward.Id);
                    }
                    break;
                case RewardType.MainUiSkin:
                    if (reward.Id <= 0 || !TableReaderV2.Parse<MainUiSkinTable>().Any(row => row.Id == reward.Id))
                        throw new InvalidDataException($"Invalid main UI skin reward {reward.Id}.");
                    session.player.OwnedMainUiSkinIds ??= [];
                    if (!session.player.OwnedMainUiSkinIds.Contains(reward.Id))
                    {
                        session.player.OwnedMainUiSkinIds.Add(reward.Id);
                        if (!result.MainUiSkinIds.Contains(reward.Id))
                            result.MainUiSkinIds.Add(reward.Id);
                    }
                    break;
                case RewardType.RelinkItem:
                {
                    int granted = v70Tx is not null
                        ? DlcRelinkModule.GrantRelinkItem(session.player, reward.Id, reward.Count, session: null, save: false)
                        : DlcRelinkModule.GrantRelinkItem(session.player, reward.Id, reward.Count, session: null, save: true);
                    if (granted > 0
                        && session.player.DlcRelink is { } relinkState
                        && relinkState.RelinkItems.TryGetValue(reward.Id, out int relinkTotal))
                    {
                        if (v70Tx is not null)
                            v70Tx.RelinkDirty = true;
                        result.RelinkItems[reward.Id] = relinkTotal;
                    }
                    break;
                }
                case RewardType.BigWorldMainlineItem:
                    if (v70Tx is not null)
                    {
                        v70Tx.StagedMainline ??= BigWorld.BigWorldMainlineModule.LoadOrCreateForTransaction(session.player.PlayerData.Id);
                        v70Tx.MainlineSnapshot ??= BigWorld.BigWorldMainlineModule.Snapshot(v70Tx.StagedMainline);
                        if (!BigWorld.BigWorldMainlineModule.GrantMainlineItem(v70Tx.StagedMainline, reward.Id, reward.Count))
                            throw new InvalidDataException($"Invalid BigWorld Mainline item reward {reward.Id}.");
                        v70Tx.MainlineDirty = true;
                    }
                    else if (!BigWorld.BigWorldMainlineModule.GrantMainlineItem(session.player, reward.Id, reward.Count))
                    {
                        throw new InvalidDataException($"Invalid BigWorld Mainline item reward {reward.Id}.");
                    }
                    break;
                case RewardType.CommanderItem:
                {
                    NotifyCommanderLevelUpdate? commanderNotify;
                    if (v70Tx is not null)
                    {
                        v70Tx.StagedCommander ??= CommanderModule.LoadOrCreateDataForTransaction(session.player);
                        v70Tx.CommanderSnapshot ??= CommanderModule.Snapshot(v70Tx.StagedCommander);
                        commanderNotify = CommanderModule.GrantCommanderItem(session.player, v70Tx.StagedCommander, reward.Id, reward.Count);
                        if (commanderNotify is null)
                            throw new InvalidDataException($"Invalid commander item reward {reward.Id}.");
                        v70Tx.CommanderDirty = true;
                    }
                    else
                    {
                        commanderNotify = CommanderModule.GrantCommanderItem(session.player, reward.Id, reward.Count);
                        if (commanderNotify is null)
                            throw new InvalidDataException($"Invalid commander item reward {reward.Id}.");
                    }
                    result.CommanderLevelUpdates.Add(commanderNotify);
                    break;
                }
                case RewardType.Pokemon:
                    break;
                case RewardType.Partner:
                    if (!TableReaderV2.Parse<AscNet.Table.V2.share.partner.PartnerTable>().Any(row => row.Id == reward.Id))
                        break;
                    session.character.Partners ??= [];
                    for (int copy = 0; copy < Math.Max(1, reward.Count); copy++)
                    {
                        PartnerData acquiredPartner = PartnerModule.CreatePartner(
                            PartnerModule.AllocatePartnerId(session.character),
                            reward.Id);
                        session.character.Partners.Add(acquiredPartner);
                        result.PartnerData.PartnerDataList.Add(acquiredPartner);
                        result.PartnerData.OperateTypes.Add(1);
                    }
                    break;
                case RewardType.Nameplate:
                    NameplateData grantedNameplate = session.character.GrantNameplate(
                        reward.Id, reward.Count, reward.NameplateGrantTime ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    if (result.Nameplates.All(value => value.Id != grantedNameplate.Id))
                        result.Nameplates.Add(grantedNameplate);
                    break;
                case RewardType.RankScore:
                    break;
                case RewardType.Medal:
                    break;
                case RewardType.SkyTower:
                    if (SkyTowerModule.Prepare(session) is null)
                        throw new InvalidDataException($"SkyTower reward {reward.Id} while Dreamhouse Tycoon is closed.");
                    SkyTowerModule.GrantItem(session.player.SkyTower, reward.Id, reward.Count);
                    result.SkyTowerChanged = true;
                    break;
                case RewardType.DrawTicket:
                    Game.DrawTicketManager.Grant(session.player, reward.Id, reward.Count, DateTimeOffset.UtcNow);
                    result.DrawTicketChanged = true;
                    break;
            }
        }

        internal static EquipData CloneEquipForNotification(EquipData equip, bool isRecycle)
        {
            return new EquipData
            {
                Id = equip.Id,
                TemplateId = equip.TemplateId,
                CharacterId = equip.CharacterId,
                Level = equip.Level,
                Exp = equip.Exp,
                Breakthrough = equip.Breakthrough,
                ResonanceInfo = equip.ResonanceInfo.ToList(),
                UnconfirmedResonanceInfo = equip.UnconfirmedResonanceInfo.ToList(),
                AwakeSlotList = equip.AwakeSlotList.ToList(),
                IsLock = equip.IsLock,
                CreateTime = equip.CreateTime,
                WeaponOverrunData = new WeaponOverrunData
                {
                    Level = equip.WeaponOverrunData.Level,
                    ActiveSuits = equip.WeaponOverrunData.ActiveSuits.ToList(),
                    ChoseSuit = equip.WeaponOverrunData.ChoseSuit
                },
                IsRecycle = isRecycle
            };
        }
    }
}
