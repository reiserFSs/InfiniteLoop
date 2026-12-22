using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.client.draw;
using AscNet.Table.V2.share.draw;
using AscNet.Table.V2.share.headportrait;
using AscNet.Table.V2.share.passport;
using AscNet.Table.V2.share.photomode;
using AscNet.Table.V2.share.signin;
using MongoDB.Driver;

namespace AscNet.GameServer.Game;

/// <summary>
/// The database tool's editors for a player's look (portrait, frame, medal, chat board, support character, birthday,
/// gender, main scene and interface coating), daily and event sign-ins, research pity and the battle pass. Each check is
/// the one the game's own request handler makes, so the tool cannot save a state the game would refuse. Writes run on
/// the player's saved data through <see cref="OfflinePlayerBuild.Run"/>, which journals them for undo.
/// </summary>
public static class OfflinePlayerMore
{
    public sealed record Option(int Id, string Name);

    public sealed record LookView(long HeadPortraitId, long HeadFrameId, long MedalId, long ChatBoardId, int AssistCharacterId,
        int BirthdayMonth, int BirthdayDay, long Gender, int BackgroundId, int MainUiSkinId,
        IReadOnlyList<Option> Portraits, IReadOnlyList<Option> Frames, IReadOnlyList<Option> Backgrounds, IReadOnlyList<Option> Skins);

    public sealed record SignInView(int Id, string Name, long ClaimCount, int TotalDays, long LastSignInTime, bool SignedToday, bool Event);

    public sealed record PityView(int PityGroupId, string Name, int Misses, int Limit, int LowerMisses, int LowerPity, bool Guaranteed,
        bool HasObtainedRare, bool HasTarget);

    public sealed record PassportTierView(int Id, string Name, bool Free, bool Owned, int Claimed, int Total);

    public sealed record PassportView(int ActivityId, string? Name, bool Open, long Exp, int Level, int MaxLevel,
        IReadOnlyList<long> LevelExp, IReadOnlyList<PassportTierView> Tiers);

    public sealed record MoreView(LookView? Look, IReadOnlyList<SignInView> SignIns, IReadOnlyList<PityView> Pity, PassportView? Passport);

    private static string Text(string? name, int id) => string.IsNullOrWhiteSpace(name) ? "#" + id : name.Trim();

    // ---------------- reading ----------------

    public static MoreView Read(long uid)
    {
        Player player = Player.TryFromPlayerId(uid) ?? throw new EditRejected("no-player", $"There is no player {uid}.");
        Character? character = Character.collection.Find(Builders<Character>.Filter.Eq(x => x.Uid, uid)).FirstOrDefault();
        Inventory? inventory = Inventory.collection.Find(Builders<Inventory>.Filter.Eq(x => x.Uid, uid)).FirstOrDefault();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return new MoreView(
            character is null || inventory is null ? null : ReadLook(player, now),
            ReadSignIns(player, now),
            ReadPity(player),
            inventory is null ? null : ReadPassport(player, inventory, now));
    }

    private static LookView ReadLook(Player player, DateTimeOffset now)
    {
        PlayerData data = player.PlayerData;
        long unix = now.ToUnixTimeSeconds();
        Dictionary<int, HeadPortraitTable> heads = TableReaderV2.Parse<HeadPortraitTable>().GroupBy(row => row.Id)
            .ToDictionary(group => group.Key, group => group.First());
        List<Option> HeadsOfType(int type) => (player.HeadPortraits ?? [])
            .Where(owned => heads.TryGetValue((int)owned.Id, out HeadPortraitTable? row) && row.Type == type
                && PlayerModule.IsHeadEntryValid(row, owned, unix))
            .Select(owned => new Option((int)owned.Id, Text(heads[(int)owned.Id].Name, (int)owned.Id)))
            .DistinctBy(option => option.Id).OrderBy(option => option.Id).ToList();
        Dictionary<int, string?> backgroundNames = TableReaderV2.Parse<BackgroundTable>().GroupBy(row => row.Id)
            .ToDictionary(group => group.Key, group => group.First().Name);
        Dictionary<int, string?> skinNames = TableReaderV2.Parse<MainUiSkinTable>().GroupBy(row => row.Id)
            .ToDictionary(group => group.Key, group => group.First().Name);
        return new LookView(data.CurrHeadPortraitId, data.CurrHeadFrameId, data.CurrMedalId, data.CurrentChatBoardId,
            player.AssistCharacterId, (int)(data.Birthday?.Mon ?? 0), (int)(data.Birthday?.Day ?? 0), data.Gender,
            player.UseBackgroundId, MainUiSkinModule.ResolveUseMainUiSkinId(player),
            HeadsOfType(1), HeadsOfType(2),
            AccountModule.BuildHaveBackgroundIds(player).Distinct().OrderBy(id => id)
                .Select(id => new Option(id, Text(backgroundNames.GetValueOrDefault(id), id))).ToList(),
            MainUiSkinModule.BuildHaveMainUiSkinIds(player).Distinct().OrderBy(id => id)
                .Select(id => new Option(id, Text(skinNames.GetValueOrDefault(id), id))).ToList());
    }

    private static List<SignInView> ReadSignIns(Player player, DateTimeOffset now)
    {
        Dictionary<int, SignInTable> signs = TableReaderV2.Parse<SignInTable>().GroupBy(row => row.Id)
            .ToDictionary(group => group.Key, group => group.First());
        List<SignInView> views = [];
        foreach (PlayerSignInState state in player.SignInStates ?? [])
        {
            if (!signs.TryGetValue(state.Id, out SignInTable? sign))
                continue;
            views.Add(new SignInView(state.Id, Text(sign.Name, state.Id), state.ClaimCount, SignInModule.TotalDays(sign),
                state.LastSignInTime, SignInModule.HasSignedToday(player, state.Id, now), sign.Type == 2));
        }
        // The daily log-in kept its counters on the player before per-sign states existed.
        if (views.All(view => view.Id != 1) && (player.SignInClaimCount > 0 || player.LastSignInTime > 0) && signs.TryGetValue(1, out SignInTable? daily))
            views.Insert(0, new SignInView(1, Text(daily.Name, 1), player.SignInClaimCount, SignInModule.TotalDays(daily), player.LastSignInTime,
                SignInModule.HasSignedToday(player, 1, now), false));
        return views.OrderBy(view => view.Id).ToList();
    }

    private static List<PityView> ReadPity(Player player)
    {
        Dictionary<int, DrawServerRuleTable> rules = TableReaderV2.Parse<DrawServerRuleTable>()
            .GroupBy(row => row.PityGroupId).ToDictionary(group => group.Key, group => group.First());
        Dictionary<int, DrawGroupRuleTable> names = TableReaderV2.Parse<DrawGroupRuleTable>().GroupBy(row => row.Id)
            .ToDictionary(group => group.Key, group => group.First());
        List<PityView> views = [];
        foreach ((int pityGroupId, PlayerDrawPityRound round) in player.DrawState?.PityRounds ?? [])
        {
            DrawServerRuleTable? rule = rules.GetValueOrDefault(pityGroupId);
            string name = names.TryGetValue(rule?.GroupId ?? pityGroupId, out DrawGroupRuleTable? row) && !string.IsNullOrWhiteSpace(row.TitleCN)
                ? row.TitleCN!.Trim() : "#" + pityGroupId;
            views.Add(new PityView(pityGroupId, name, round.Misses, round.Limit, round.LowerMisses, rule?.LowerPity ?? 0, round.GuaranteedTarget,
                round.HasObtainedRare, (rule?.TargetPercent ?? 0) is > 0 and < 100));
        }
        return views.OrderBy(view => view.PityGroupId).ToList();
    }

    private static PassportView ReadPassport(Player player, Inventory inventory, DateTimeOffset now)
    {
        PassportActivityTable? open = PassportModule.ResolveOpenActivity(now);
        int activityId = player.Passport.ActivityId > 0 ? player.Passport.ActivityId : open?.Id ?? 0;
        PassportActivityTable? activity = TableReaderV2.Parse<PassportActivityTable>().FirstOrDefault(row => row.Id == activityId);
        long exp = inventory.CombinedCount(Inventory.PassportExp, now);
        List<PassportLevelTable> levels = TableReaderV2.Parse<PassportLevelTable>().Where(row => row.ActivityId == activityId)
            .OrderBy(row => row.Level).ToList();
        List<PassportRewardTable> rewards = TableReaderV2.Parse<PassportRewardTable>().ToList();
        List<PassportTierView> tiers = TableReaderV2.Parse<PassportTypeInfoTable>().Where(row => row.ActivityId == activityId).OrderBy(row => row.Id)
            .Select(type =>
            {
                PassportStateInfo? info = player.Passport.PassportInfos.FirstOrDefault(candidate => candidate.Id == type.Id);
                bool free = type.IsFree == 1;
                return new PassportTierView(type.Id, Text(type.Name, type.Id), free, free || info is not null, info?.GotRewardList.Count ?? 0,
                    rewards.Count(row => row.PassportId == type.Id));
            }).ToList();
        return new PassportView(activityId, activity?.Name, open is not null && open.Id == activityId && player.Passport.ActivityId == activityId,
            exp, PassportModule.ResolveLevel(activityId, exp), levels.Count == 0 ? 0 : levels.Max(row => row.Level),
            levels.Select(row => (long)(row.TotalExp ?? 0)).ToList(), tiers);
    }

    // ---------------- writing ----------------

    /// <summary>The look fields to change; null leaves a field as it is.</summary>
    public sealed record LookChange(long? HeadPortraitId, long? HeadFrameId, long? MedalId, long? ChatBoardId, int? AssistCharacterId,
        int? BirthdayMonth, int? BirthdayDay, long? Gender, int? BackgroundId, int? MainUiSkinId);

    public static OfflinePlayerBuild.Outcome SetLook(long uid, LookChange change) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: look ({string.Join(", ", LookNotes(change))})", session =>
        {
            Player player = session.player;
            PlayerData data = player.PlayerData;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!LookNotes(change).Any())
                throw new EditRejected("missing", "Nothing to change.");
            if (change.HeadPortraitId is long portrait)
            {
                if (!CanWearHead(player, portrait, type: 1, now))
                    throw new EditRejected("not-owned", $"The player cannot wear portrait {portrait}.");
                data.CurrHeadPortraitId = portrait;
            }
            if (change.HeadFrameId is long frame)
            {
                if (!CanWearHead(player, frame, type: 2, now))
                    throw new EditRejected("not-owned", $"The player cannot wear frame {frame}.");
                data.CurrHeadFrameId = frame;
            }
            if (change.MedalId is long medal)
            {
                if (medal != 0 && player.UnlockedMedals.All(owned => owned.Id != medal))
                    throw new EditRejected("not-owned", $"The player does not have medal {medal}.");
                data.CurrMedalId = medal;
            }
            if (change.ChatBoardId is long board)
            {
                if (board != 0 && (player.UnlockedChatBoards ?? []).All(owned => owned.Id != board))
                    throw new EditRejected("not-owned", $"The player does not have chat board {board}.");
                data.CurrentChatBoardId = board;
            }
            if (change.AssistCharacterId is int assist)
            {
                if (session.character.Characters.All(row => (int)row.Id != assist))
                    throw new EditRejected("not-owned", $"The player does not have character {assist}.");
                player.AssistCharacterId = assist;
            }
            if (change.BirthdayMonth is not null || change.BirthdayDay is not null)
            {
                int month = change.BirthdayMonth ?? (int)(data.Birthday?.Mon ?? 0);
                int day = change.BirthdayDay ?? (int)(data.Birthday?.Day ?? 0);
                // Any year that has 29 February: the game keeps a birthday as month and day only.
                if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(2024, month))
                    throw new EditRejected("bad-date", $"{month}/{day} is not a date.");
                data.Birthday = new Birthday { Mon = month, Day = day };
            }
            if (change.Gender is long gender)
            {
                // Same range as ChangePlayerGenderRequest; the time of the player's own last change is left as it is.
                if (gender is < 1 or > 3)
                    throw new EditRejected("bad-gender", "Gender must be 1, 2 or 3.");
                data.Gender = gender;
            }
            if (change.BackgroundId is int background)
            {
                if (!AccountModule.BuildHaveBackgroundIds(player).Contains(background))
                    throw new EditRejected("not-owned", $"The player does not have scene {background}.");
                player.UseBackgroundId = background;
            }
            if (change.MainUiSkinId is int skin)
            {
                if (!MainUiSkinModule.SkinExists(skin) || !MainUiSkinModule.BuildHaveMainUiSkinIds(player).Contains(skin))
                    throw new EditRejected("not-owned", $"The player does not have interface coating {skin}.");
                player.UseMainUiSkinId = skin;
            }
            player.SaveChecked();
            return 1;
        });

    private static IEnumerable<string> LookNotes(LookChange change)
    {
        if (change.HeadPortraitId is not null) yield return "portrait " + change.HeadPortraitId;
        if (change.HeadFrameId is not null) yield return "frame " + change.HeadFrameId;
        if (change.MedalId is not null) yield return "medal " + change.MedalId;
        if (change.ChatBoardId is not null) yield return "chat board " + change.ChatBoardId;
        if (change.AssistCharacterId is not null) yield return "support character " + change.AssistCharacterId;
        if (change.BirthdayMonth is not null || change.BirthdayDay is not null) yield return "birthday";
        if (change.Gender is not null) yield return "gender " + change.Gender;
        if (change.BackgroundId is not null) yield return "scene " + change.BackgroundId;
        if (change.MainUiSkinId is not null) yield return "interface coating " + change.MainUiSkinId;
    }

    /// <summary>Same rule as SetHeadPortraitRequest / SetHeadFrameRequest: owned, of that type, and not expired.</summary>
    private static bool CanWearHead(Player player, long id, int type, long now)
    {
        HeadPortraitTable? row = TableReaderV2.Parse<HeadPortraitTable>().Find(candidate => candidate.Id == id);
        HeadPortraitList? owned = (player.HeadPortraits ?? []).Find(candidate => candidate.Id == id);
        return row is not null && row.Type == type && owned is not null && PlayerModule.IsHeadEntryValid(row, owned, now);
    }

    /// <summary>
    /// Lets the player claim today's sign-in reward again: the next claim goes on to the next day of the sign-in, as a
    /// claim on a new day would. Claimed days and their receipts are left alone.
    /// </summary>
    public static OfflinePlayerBuild.Outcome ReopenSignIn(long uid, int signId) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: sign-in {signId} can be claimed again today", session =>
        {
            Player player = session.player;
            if (!TableReaderV2.Parse<SignInTable>().Any(row => row.Id == signId))
                throw new EditRejected("bad-sign-in", $"There is no sign-in {signId}.");
            PlayerSignInState? state = (player.SignInStates ?? []).FirstOrDefault(candidate => candidate.Id == signId);
            bool legacy = state is null && signId == 1 && player.LastSignInTime > 0;
            if (state is null && !legacy)
                throw new EditRejected("not-started", $"The player has not used sign-in {signId} yet.");
            if (!SignInModule.HasSignedToday(player, signId, DateTimeOffset.UtcNow))
                throw new EditRejected("not-claimed-today", "Today's reward has not been claimed yet, so it can already be claimed.");
            if (state is not null)
                state.LastSignInTime = 0;
            else
                player.LastSignInTime = 0;
            player.SaveChecked();
            return 1;
        });

    /// <summary>
    /// Sets how far a research pool's pity has run. Only a pool the player has drawn from has a pity round; its limit was
    /// rolled by the game and stays as it is.
    /// </summary>
    public static OfflinePlayerBuild.Outcome SetPity(long uid, int pityGroupId, int? misses, int? lowerMisses, bool? guaranteed) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: research pity {pityGroupId}", session =>
        {
            Player player = session.player;
            if (player.DrawState?.PityRounds.TryGetValue(pityGroupId, out PlayerDrawPityRound? round) != true || round is null)
                throw new EditRejected("not-started", $"The player has not drawn from pity group {pityGroupId} yet.");
            DrawServerRuleTable? rule = TableReaderV2.Parse<DrawServerRuleTable>().FirstOrDefault(row => row.PityGroupId == pityGroupId);
            if (misses is null && lowerMisses is null && guaranteed is null)
                throw new EditRejected("missing", "Nothing to change.");
            if (misses is int m)
            {
                if (m < 0 || m >= Math.Max(round.Limit, 1))
                    throw new EditRejected("bad-number", $"The count since the last top-rank pull must be 0-{Math.Max(round.Limit - 1, 0)}.");
                round.Misses = m;
            }
            if (lowerMisses is int l)
            {
                int lowerPity = rule?.LowerPity ?? 0;
                if (lowerPity <= 0 || l < 0 || l >= lowerPity)
                    throw new EditRejected("bad-number", lowerPity <= 0 ? "This pool has no lower-rank guarantee."
                        : $"The count since the last second-rank pull must be 0-{lowerPity - 1}.");
                round.LowerMisses = l;
            }
            if (guaranteed is bool g)
            {
                if ((rule?.TargetPercent ?? 0) is <= 0 or >= 100 && g)
                    throw new EditRejected("not-allowed", "This pool has no chance of missing its target, so there is nothing to guarantee.");
                round.GuaranteedTarget = g;
            }
            player.SaveChecked();
            return 1;
        });

    /// <summary>
    /// Sets the battle pass level of the open season by setting the pass experience to that level's total, as buying
    /// levels does. The season must be open and the player's current one.
    /// </summary>
    public static OfflinePlayerBuild.Outcome SetPassportLevel(long uid, int level) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: battle pass level {level}", session =>
        {
            PassportActivityTable activity = OpenSeason(session);
            List<PassportLevelTable> levels = TableReaderV2.Parse<PassportLevelTable>().Where(row => row.ActivityId == activity.Id).ToList();
            PassportLevelTable row = levels.FirstOrDefault(candidate => candidate.Level == level)
                ?? throw new EditRejected("bad-level", $"The battle pass has levels 1-{(levels.Count == 0 ? 0 : levels.Max(x => x.Level))}.");
            long target = row.TotalExp ?? 0;
            long current = session.inventory.CombinedCount(Inventory.PassportExp, DateTimeOffset.UtcNow);
            if (target == current)
                return 0;
            if (target - current is > int.MaxValue or < int.MinValue)
                throw new EditRejected("bad-number", "That is too far for one step.");
            session.inventory.Do(Inventory.PassportExp, (int)(target - current));
            session.inventory.SaveChecked();
            return 1;
        });

    /// <summary>
    /// Opens a paid battle pass tier without its cost and gives what buying it gives, through the same reward receipt as
    /// a purchase, so it can never be given twice.
    /// </summary>
    public static OfflinePlayerBuild.Outcome UnlockPassportTier(long uid, int tierId) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: battle pass tier {tierId} opened", session =>
        {
            PassportActivityTable activity = OpenSeason(session);
            PassportTypeInfoTable type = TableReaderV2.Parse<PassportTypeInfoTable>().FirstOrDefault(row => row.Id == tierId && row.ActivityId == activity.Id)
                ?? throw new EditRejected("bad-tier", $"This season has no battle pass tier {tierId}.");
            if (type.IsFree == 1 || session.player.Passport.PassportInfos.Any(info => info.Id == type.Id))
                throw new EditRejected("already", "The player already has this tier.");
            if (type.RewardId is int rewardId and > 0)
            {
                if (!PassportModule.TryPlan([rewardId], out List<PassportModule.PlannedGood> plan) || !PassportModule.CanApplyItems(session, plan))
                    throw new EditRejected("not-allowed", "The tier's rewards cannot be given (a bag limit would be passed).");
                RewardHandler.ApplyRewardsOnceAndPersist(
                    [new RewardGrant($"passport-tier:{activity.Id}:{type.Id}", plan.Select(entry => entry.Table).ToList())], session);
            }
            session.player.Passport.PassportInfos.Add(new PassportStateInfo { Id = type.Id });
            session.player.SaveChecked();
            return 1;
        });

    /// <summary>
    /// Makes a tier's level rewards claimable again: clears what the player has claimed and the receipts that would
    /// otherwise stop a second claim.
    /// </summary>
    public static OfflinePlayerBuild.Outcome ResetPassportClaims(long uid, int tierId) =>
        OfflinePlayerBuild.Run(uid, $"player {uid}: battle pass tier {tierId} rewards claimable again", session =>
        {
            PassportActivityTable activity = OpenSeason(session);
            PassportTypeInfoTable type = TableReaderV2.Parse<PassportTypeInfoTable>().FirstOrDefault(row => row.Id == tierId && row.ActivityId == activity.Id)
                ?? throw new EditRejected("bad-tier", $"This season has no battle pass tier {tierId}.");
            PassportStateInfo? info = session.player.Passport.PassportInfos.FirstOrDefault(candidate => candidate.Id == type.Id);
            string prefix = $"passport-reward:{activity.Id}:{type.Id}:";
            int receipts = session.inventory.AppliedRewardClaims.RemoveAll(key => key.StartsWith(prefix, StringComparison.Ordinal))
                + session.character.AppliedRewardClaims.RemoveAll(key => key.StartsWith(prefix, StringComparison.Ordinal));
            int claimed = info?.GotRewardList.Count ?? 0;
            if (claimed == 0 && receipts == 0)
                return 0;
            info?.GotRewardList.Clear();
            session.player.SaveChecked();
            session.inventory.SaveChecked();
            session.character.SaveChecked();
            return 1;
        });

    private static PassportActivityTable OpenSeason(Session session)
    {
        if (!PassportModule.TryActiveActivity(session, out PassportActivityTable? activity))
            throw new EditRejected("no-season", "No battle pass season is open for this player right now. It starts when they next enter the game during a season.");
        return activity;
    }
}
