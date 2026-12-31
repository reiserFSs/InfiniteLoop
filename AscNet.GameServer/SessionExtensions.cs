using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.player;
using AscNet.Table.V2.share.reward;

namespace AscNet.GameServer
{
    public static class SessionExtensions
    {
        private static readonly Lazy<PlayerTable[]> OrderedPlayerLevels = new(
            static () => TableReaderV2.Parse<PlayerTable>()
                .OrderBy(static playerLevel => playerLevel.Level)
                .ToArray());

        private static readonly Lazy<HonorLevelTable[]> OrderedHonorLevels = new(
            static () => TableReaderV2.Parse<HonorLevelTable>()
                .OrderBy(static honorLevel => honorLevel.HonorLevel)
                .ToArray());

        [ThreadStatic]
        private static bool _inExpSanityCheck;

        internal static int MaxPlayerLevel =>
            OrderedPlayerLevels.Value.Length > 0 ? OrderedPlayerLevels.Value[^1].Level : 0;

        internal static int MaxHonorLevel =>
            OrderedHonorLevels.Value.Length > 0 ? OrderedHonorLevels.Value[^1].HonorLevel : 1;

        internal static bool IsHonorLevelOpen(Player player)
        {
            int maxLevel = MaxPlayerLevel;
            return maxLevel > 0 && player.PlayerData.Level >= maxLevel;
        }

        internal static HonorLevelTable? GetHonorLevelRow(long honorLevel)
        {
            HonorLevelTable[] rows = OrderedHonorLevels.Value;
            if (rows.Length == 0)
                return null;
            int clamped = (int)Math.Clamp(honorLevel < 1 ? rows[0].HonorLevel : honorLevel, rows[0].HonorLevel, rows[^1].HonorLevel);
            return rows.FirstOrDefault(r => r.HonorLevel == clamped) ?? rows[0];
        }

        internal static PlayerTable? GetPlayerLevelRow(long level)
        {
            PlayerTable[] rows = OrderedPlayerLevels.Value;
            if (rows.Length == 0)
                return null;
            int clamped = (int)Math.Clamp(level < 1 ? rows[0].Level : level, rows[0].Level, rows[^1].Level);
            return rows.FirstOrDefault(r => r.Level == clamped) ?? rows[0];
        }

        internal static int GetMaxFriendCount(Player player)
        {
            if (IsHonorLevelOpen(player) && GetHonorLevelRow(player.PlayerData.HonorLevel) is { } honorRow)
                return honorRow.MaxFriendCount;
            return GetPlayerLevelRow(player.PlayerData.Level)?.MaxFriendCount ?? 0;
        }

        /// <summary>
        /// Please invoke after messing with TeamExp(commandant exp) count!
        /// </summary>
        /// <param name="session"></param>
        public static void ExpSanityCheck(this Session session)
        {
            if (_inExpSanityCheck)
                return;

            _inExpSanityCheck = true;
            try
            {
                ExpSanityCheckCore(session);
            }
            finally
            {
                _inExpSanityCheck = false;
            }
        }

        private static void ExpSanityCheckCore(Session session)
        {
            PlayerTable[] playerLevels = OrderedPlayerLevels.Value;
            if (playerLevels.Length == 0)
                return;

            if (ClampPlayerLevelToConfiguredMaximum(session, playerLevels))
            {
                session.SendPush(new NotifyPlayerLevel
                {
                    Level = (int)session.player.PlayerData.Level
                });
            }

            Item? expItem = session.inventory.Items.FirstOrDefault(x => x.Id == Inventory.TeamExp);
            if (expItem is null)
                return;

            int playerLevelIndex = 0;
            while (playerLevelIndex < playerLevels.Length
                && playerLevels[playerLevelIndex].Level != session.player.PlayerData.Level)
            {
                playerLevelIndex++;
            }

            if (playerLevelIndex == playerLevels.Length)
                return;

            bool leveledUp = false;
            while (playerLevelIndex + 1 < playerLevels.Length)
            {
                PlayerTable playerLevel = playerLevels[playerLevelIndex];
                if (expItem.Count < playerLevel.MaxExp)
                    break;

                PlayerTable nextPlayerLevel = playerLevels[++playerLevelIndex];
                expItem.Count -= playerLevel.MaxExp;
                expItem.RefreshTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                session.player.PlayerData.Level = nextPlayerLevel.Level;
                leveledUp = true;

                NotifyPlayerLevel notifyPlayerLevel = new()
                {
                    Level = (int)session.player.PlayerData.Level
                };
                NotifyItemDataList notifyItemDataList = new();
                notifyItemDataList.ItemDataList.Add(expItem);
                notifyItemDataList.ItemDataList.Add(session.inventory.Do(Inventory.ActionPoint, playerLevel.FreeActionPoint));

                session.SendPush(notifyPlayerLevel);
                session.SendPush(notifyItemDataList);
            }

            if (leveledUp)
            {
                MentorModule.OnPlayerLevelChanged(session);
                ArenaModule.OnPlayerLevelChanged(session);
                BossModule.OnPlayerLevelChanged(session);
                P2P.P2PBridge.SyncLocalProfile(session);
            }

            ProcessHonorLevelRollover(session, expItem);
        }

        private static void ProcessHonorLevelRollover(Session session, Item expItem)
        {
            HonorLevelTable[] honorLevels = OrderedHonorLevels.Value;
            if (honorLevels.Length == 0 || !IsHonorLevelOpen(session.player))
                return;

            int minHonor = honorLevels[0].HonorLevel;
            int maxHonor = honorLevels[^1].HonorLevel;
            if (session.player.PlayerData.HonorLevel < minHonor)
                session.player.PlayerData.HonorLevel = minHonor;
            else if (session.player.PlayerData.HonorLevel > maxHonor)
                session.player.PlayerData.HonorLevel = maxHonor;

            int honorIndex = 0;
            while (honorIndex < honorLevels.Length && honorLevels[honorIndex].HonorLevel != session.player.PlayerData.HonorLevel)
                honorIndex++;

            if (honorIndex == honorLevels.Length)
                return;

            long prevExp = expItem.Count;
            long prevRefresh = expItem.RefreshTime;
            long prevHonor = session.player.PlayerData.HonorLevel;

            List<RewardGoodsTable> pendingRewards = [];
            bool honorLeveledUp = false;
            while (honorIndex + 1 < honorLevels.Length)
            {
                HonorLevelTable current = honorLevels[honorIndex];
                if (current.MaxExp <= 0 || expItem.Count < current.MaxExp)
                    break;

                expItem.Count -= current.MaxExp;
                expItem.RefreshTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                session.player.PlayerData.HonorLevel = honorLevels[++honorIndex].HonorLevel;
                honorLeveledUp = true;

                if (current.RewardId > 0)
                    pendingRewards.AddRange(RewardHandler.GetRewardGoods(current.RewardId));
            }

            if (!honorLeveledUp)
                return;

            RewardApplicationResult? rewardResult;
            try
            {
                rewardResult = pendingRewards.Count > 0
                    ? RewardHandler.ApplyRewards(pendingRewards, session)
                    : null;
            }
            catch
            {
                expItem.Count = prevExp;
                expItem.RefreshTime = prevRefresh;
                session.player.PlayerData.HonorLevel = prevHonor;
                throw;
            }

            bool expIncludedInRewards = rewardResult?.ItemData.ItemDataList.Any(item => item.Id == Inventory.TeamExp) == true;
            if (!expIncludedInRewards)
                session.SendPush(new NotifyItemDataList { ItemDataList = { expItem } });

            rewardResult?.SendPushes(session);
            session.SendPush(new NotifyHonorLevel { HonorLevel = (int)session.player.PlayerData.HonorLevel });
            TaskModule.SendConditionTypeSync(session, 10117);
            P2P.P2PBridge.SyncLocalProfile(session);
        }

        public static bool ClampPlayerLevelToConfiguredMaximum(this Session session)
        {
            return ClampPlayerLevelToConfiguredMaximum(session, OrderedPlayerLevels.Value);
        }

        private static bool ClampPlayerLevelToConfiguredMaximum(Session session, PlayerTable[] playerLevels)
        {
            if (playerLevels.Length == 0)
                return false;

            int maximumLevel = playerLevels[^1].Level;

            if (session.player.PlayerData.Level <= maximumLevel)
                return false;

            session.player.PlayerData.Level = maximumLevel;
            return true;
        }
    }
}
