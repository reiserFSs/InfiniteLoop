using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.chat;
using AscNet.Table.V2.share.condition;
using AscNet.Table.V2.share.config;
using AscNet.Table.V2.share.dormitory.furniture;
using AscNet.Table.V2.share.headportrait;
using AscNet.Table.V2.share.medal;
using AscNet.Table.V2.share.nameplate;
using AscNet.Table.V2.share.scoretitle;

namespace AscNet.GameServer.Game;

/// <summary>Why an unlock was refused, in words the in-game command replies with.</summary>
public sealed class CosmeticsException(string message) : Exception(message);

/// <summary>
/// The session-independent core of the in-game <c>/unlock</c> command: which medals, nameplates, emojis, titles, chat
/// boards, portraits and furniture a grant covers, and applying them through the normal reward path. Nothing here saves or
/// sends anything; the command saves and pushes to the client, and the database tool saves for a player who is not in the
/// game (<see cref="OfflineGrants"/>).
/// </summary>
public static class Cosmetics
{
    /// <summary>Condition.Type the client uses for score-title quality thresholds (Params[0] = title id, Params[1] = score).</summary>
    private const int ScoreTitleConditionType = 15103;
    private const string FurnitureCapKey = "DormMaxTotalFurnitureCount";

    /// <summary>What a kind resolves to: rewards to apply, plus what was left alone.</summary>
    internal sealed record Plan(List<Reward> Rewards, int Total, int Already, int Unsupported, int Timed, int Refreshed = 0)
    {
        /// <summary>Portraits whose lapsed entry was renewed in place (not a reward).</summary>
        public List<HeadPortraitList> RefreshedHeads { get; init; } = [];

        /// <summary>A single grouped portrait that is already owned: resent so the client activates that member.</summary>
        public List<HeadPortraitList> SyncedGroup { get; init; } = [];
    }

    internal sealed record MedalResult(List<MedalUnlockState> Changed, int Total, int Already, int Timed);

    internal sealed record GrantResult(RewardApplicationResult Pushes, int Granted, int Rejected);

    internal sealed record FurnitureResult(RewardApplicationResult Result, int Count, int Stored, int Cap);

    private static List<T> Pick<T>(IEnumerable<T> rows, Func<T, int> idOf, bool all, int id, string what)
    {
        List<T> picked = all ? rows.ToList() : rows.Where(row => idOf(row) == id).ToList();
        if (picked.Count == 0)
            throw new CosmeticsException(all ? $"The client has no {what}." : $"Unknown {what} id {id}.");
        return picked;
    }

    /// <summary>Unlocks medals directly in the player's list (medals are not a reward type); returns the entries it changed.</summary>
    internal static MedalResult Medals(Session session, bool all, int id, long now)
    {
        List<MedalTable> rows = Pick(TableReaderV2.Parse<MedalTable>(), row => row.Id, all, id, "medal");
        List<MedalUnlockState> changed = [];
        int already = 0, timed = 0;
        foreach (MedalTable row in rows)
        {
            long keepTime = Convert.ToInt64(row.KeepTime);
            MedalUnlockState? owned = session.player.UnlockedMedals.Find(medal => medal.Id == row.Id);
            if (owned is not null && (owned.KeepTime == 0 || owned.Time + owned.KeepTime > now))
            {
                already++;
                continue;
            }
            if (owned is null)
                session.player.UnlockedMedals.Add(owned = new MedalUnlockState { Id = row.Id });
            owned.Time = now;
            owned.KeepTime = keepTime;
            changed.Add(owned);
            if (keepTime > 0)
                timed++;
        }
        return new MedalResult(changed, rows.Count, already, timed);
    }

    internal static Plan Nameplates(Session session, bool all, int id, long now)
    {
        List<NameplateTable> rows = Pick(TableReaderV2.Parse<NameplateTable>(), row => row.Id, all, id, "nameplate");
        int unsupported = rows.Count(row => !Character.IsGrantableNameplate(row));
        if (!all && unsupported > 0)
            throw new CosmeticsException($"Nameplate {id} is not a directly awardable tier (it is converted or promoted by the game).");

        // A group holds one nameplate at its best owned tier, so 'all' asks for each group's top tier.
        IEnumerable<NameplateTable> targets = rows.Where(row => Character.IsGrantableNameplate(row));
        if (all)
            targets = targets.GroupBy(row => row.Group).Select(group => group.MaxBy(row => row.NameplateQuality)!);

        List<Reward> rewards = [];
        int already = 0, timed = 0;
        foreach (NameplateTable target in targets)
        {
            NameplateData? owned = session.character.Nameplates
                .FirstOrDefault(value => Character.GetNameplateConfig(value.Id)?.Group == target.Group);
            if (owned is not null && (owned.EndTime == 0 || owned.EndTime > now)
                && Character.GetNameplateConfig(owned.Id)!.NameplateQuality >= target.NameplateQuality)
            {
                already++;
                continue;
            }
            rewards.Add(new Reward { Id = target.Id, Type = RewardType.Nameplate });
            if (target.Duration > 0)
                timed++;
        }
        return new Plan(rewards, all ? rows.Count : 1, already, all ? unsupported : 0, timed);
    }

    internal static Plan Emojis(Session session, bool all, int id, long now)
    {
        List<EmojiTable> rows = Pick(TableReaderV2.Parse<EmojiTable>(), row => row.Id, all, id, "emoji");
        List<Reward> rewards = [];
        int already = 0, timed = 0;
        foreach (EmojiTable row in rows)
        {
            // Free and permanent emojis are usable by everyone; only timed ones need an owned entry.
            if (session.character.CanUseChatEmoji(row.Id, now))
            {
                already++;
                continue;
            }
            rewards.Add(new Reward { Id = row.Id, Type = RewardType.ChatEmoji });
            timed++;
        }
        return new Plan(rewards, rows.Count, already, 0, timed);
    }

    internal static Plan Titles(Session session, bool all, int id)
    {
        List<ScoreTitleTable> rows = Pick(TableReaderV2.Parse<ScoreTitleTable>(), row => row.Id, all, id, "title");
        Dictionary<int, ConditionTable> conditions = TableReaderV2.Parse<ConditionTable>()
            .Where(row => row.Type == ScoreTitleConditionType)
            .ToDictionary(row => row.Id);

        List<Reward> rewards = [];
        int already = 0, unsupported = 0;
        foreach (ScoreTitleTable row in rows)
        {
            // Same rule the reward path enforces: every quality step needs a score condition for this title.
            if (row.QualityConditions.Count != row.Qualities.Count
                || row.QualityConditions.Any(conditionId => !conditions.TryGetValue(conditionId, out ConditionTable? condition)
                    || condition.Params.Count < 2 || condition.Params[0] != row.Id))
            {
                if (!all)
                    throw new CosmeticsException($"Title {id} has quality conditions the server cannot award.");
                unsupported++;
                continue;
            }

            // The reward adds score, so ask for exactly what reaches the highest quality step.
            int topScore = row.QualityConditions.Select(conditionId => conditions[conditionId].Params[1]).DefaultIfEmpty(1).Max();
            int owned = session.character.ScoreTitles?.FirstOrDefault(title => title.Id == (uint)row.Id)?.Score ?? 0;
            if (owned >= topScore)
            {
                already++;
                continue;
            }
            rewards.Add(new Reward { Id = row.Id, Type = RewardType.Collection, Count = topScore - owned });
        }
        return new Plan(rewards, rows.Count, already, unsupported, 0);
    }

    internal static Plan ChatBoards(Session session, bool all, int id, long now)
    {
        List<ChatBoardTable> rows = Pick(TableReaderV2.Parse<ChatBoardTable>(), row => row.Id, all, id, "chat board");
        List<Reward> rewards = [];
        int already = 0, timed = 0;
        foreach (ChatBoardTable row in rows)
        {
            ChatBoardUnlockState? owned = session.player.UnlockedChatBoards?.Find(unlock => unlock.Id == row.Id);
            if (owned is not null && (owned.EndTime == 0 || owned.EndTime > now))
            {
                already++;
                continue;
            }
            rewards.Add(new Reward { Id = row.Id, Type = RewardType.ChatBoard });
            if (row.Duration > 0)
                timed++;
        }
        return new Plan(rewards, rows.Count, already, 0, timed);
    }

    /// <summary>
    /// Portrait rewards for the missing entries. A lapsed owned entry is renewed in place (in <see cref="Plan.RefreshedHeads"/>),
    /// which the caller saves.
    /// </summary>
    internal static Plan Portraits(Session session, bool all, int id, long now)
    {
        List<HeadPortraitTable> rows = Pick(TableReaderV2.Parse<HeadPortraitTable>(), row => row.Id, all, id, "portrait");
        List<Reward> rewards = [];
        List<HeadPortraitList> refreshed = [];
        List<HeadPortraitList> syncedGroup = [];
        int already = 0, unsupported = 0, timed = 0;
        foreach (HeadPortraitTable row in rows)
        {
            // Expire marks a retired frame the client hides unless it is still held.
            if (Convert.ToInt32(row.Expire) != 0)
            {
                if (!all)
                    throw new CosmeticsException($"Portrait {id} is retired and hidden by the client.");
                unsupported++;
                continue;
            }
            if (session.player.HeadPortraits.FirstOrDefault(head => head.Id == row.Id) is { } existing)
            {
                if (!PlayerModule.IsHeadEntryValid(row, existing, now))
                {
                    existing.BeginTime = now;
                    if (existing.LeftCount < 1)
                        existing.LeftCount = 1;
                    refreshed.Add(existing);
                    if (Convert.ToInt32(row.LimitType) != 0)
                        timed++;
                    continue;
                }
                if (!all && (row.GroupId ?? 0) > 0)
                    syncedGroup.Add(existing);
                already++;
                continue;
            }
            rewards.Add(new Reward { Id = row.Id, Type = RewardType.HeadPortrait });
            if (Convert.ToInt32(row.LimitType) != 0)
                timed++;
        }
        return new Plan(rewards, rows.Count, already, unsupported, timed, refreshed.Count)
        {
            RefreshedHeads = refreshed,
            SyncedGroup = syncedGroup,
        };
    }

    /// <summary>Applies each reward of a plan through the normal grant path, one at a time; a reward the rules refuse is counted.</summary>
    internal static GrantResult Grant(Session session, Plan plan)
    {
        RewardApplicationResult pushes = new();
        int granted = 0, rejected = 0;
        foreach (Reward reward in plan.Rewards)
        {
            try
            {
                pushes.AddPushes(RewardHandler.ApplyRewards([reward], session));
                granted++;
            }
            catch (InvalidDataException)
            {
                rejected++;
            }
        }
        return new GrantResult(pushes, granted, rejected);
    }

    /// <summary>The furniture a reward row can grant, the dorm storage cap and what is stored now.</summary>
    internal static FurnitureResult Furniture(Session session, int furnitureId, int count)
    {
        if (!TableReaderV2.Parse<FurnitureTable>().Any(row => row.Id == furnitureId))
            throw new CosmeticsException($"Unknown furniture id {furnitureId}.");
        if (count <= 0)
            throw new CosmeticsException("The furniture count must be a positive number.");

        // Grants go through a FurnitureReward row (it fixes the attributes); rows without one are not obtainable.
        FurnitureRewardTable? reward = TableReaderV2.Parse<FurnitureRewardTable>()
            .FirstOrDefault(row => row.FurnitureId == furnitureId);
        if (reward is null)
            throw new CosmeticsException($"Furniture {furnitureId} has no reward entry and cannot be granted.");

        int cap = FurnitureCap();
        int stored = session.player.Dorm.Furniture.Count;
        if (count > cap - stored)
            throw new CosmeticsException($"Dorm storage holds {stored} of {cap} furniture; only {Math.Max(0, cap - stored)} more fit.");

        try
        {
            RewardApplicationResult result = RewardHandler.ApplyRewards(
                [new Reward { Id = reward.Id, Type = RewardType.Furniture, Count = count }], session);
            return new FurnitureResult(result, count, stored, cap);
        }
        catch (InvalidDataException)
        {
            throw new CosmeticsException($"Furniture {furnitureId} was rejected by the dorm rules.");
        }
    }

    /// <summary>Whether a furniture row has a reward entry, that is, whether the game can grant it.</summary>
    public static bool IsGrantableFurniture(int furnitureId) =>
        TableReaderV2.Parse<FurnitureRewardTable>().Any(row => row.FurnitureId == furnitureId);

    public static int FurnitureCap() =>
        int.TryParse(TableReaderV2.Parse<ConfigTable>().FirstOrDefault(row => row.Key == FurnitureCapKey)?.Value, out int configured)
            ? configured : int.MaxValue;

    public static string Report(string noun, int granted, int total, int already, int skipped, int timed)
    {
        string text = $"Unlocked {granted} {noun}; {already} already owned; {total} in the client table";
        if (skipped > 0)
            text += $"; {skipped} skipped (the server cannot award them)";
        if (timed > 0 && granted > 0)
            text += $"; timed entries keep their table duration";
        return text + ".";
    }
}
