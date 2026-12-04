using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer.Game;
using AscNet.Table.V2.share.condition;
using AscNet.Table.V2.share.functional;
using AscNet.Table.V2.share.theatre5;
using System.Globalization;

namespace AscNet.GameServer.Handlers;

internal enum Theatre5Mode
{
    Pvp = 1,
    Pve = 2
}

internal enum Theatre5AdventureStatus
{
    PveEvent = 1,
    Initialized = 2,
    SkillChoice = 3,
    Shopping = 4,
    PvpMatched = 5,
    InBattle = 6,
    RoundSettled = 7,
    PvpExtraChoice = 8
}

internal static partial class Theatre5Module
{
    internal static bool TryReadMode(int rawMode, out Theatre5Mode mode)
    {
        if (rawMode == (int)Theatre5Mode.Pvp) { mode = Theatre5Mode.Pvp; return true; }
        if (rawMode == (int)Theatre5Mode.Pve) { mode = Theatre5Mode.Pve; return true; }
        mode = default;
        return false;
    }

    internal static Theatre5Mode CurrentMode(Theatre5DataDb data)
    {
        Require(TryReadMode(data.PvpType, out Theatre5Mode mode), 20280001);
        return mode;
    }

    internal static void SetMode(Theatre5DataDb data, Theatre5Mode mode) => data.PvpType = (int)mode;

    internal static Theatre5AdventureData? TryGetAdventure(Theatre5DataDb data) =>
        TryReadMode(data.PvpType, out Theatre5Mode mode)
            ? mode == Theatre5Mode.Pvp ? data.PvpAdventureData : data.PveAdventureData
            : null;

    internal static Theatre5AdventureStatus ReadStatus(Theatre5AdventureData adventure) =>
        Enum.IsDefined(typeof(Theatre5AdventureStatus), adventure.Status)
            ? (Theatre5AdventureStatus)adventure.Status
            : default;

    internal static void TransitionStatus(Theatre5AdventureData adventure, Theatre5AdventureStatus next)
    {
        if (next == Theatre5AdventureStatus.PveEvent)
            Require(adventure is Theatre5PveAdventureData, 20280006);
        if (next is Theatre5AdventureStatus.PvpMatched or Theatre5AdventureStatus.PvpExtraChoice)
            Require(adventure is Theatre5PvpAdventureData, 20280006);
        if (next == Theatre5AdventureStatus.SkillChoice)
            Require(adventure.SkillChoiceData is not null, 20281001);
        else
            adventure.SkillChoiceData = null;
        adventure.Status = (int)next;
    }

    internal static void EnterSkillChoice(Theatre5AdventureData adventure, Theatre5SkillChoiceData skillChoice)
    {
        adventure.SkillChoiceData = skillChoice;
        TransitionStatus(adventure, Theatre5AdventureStatus.SkillChoice);
    }

    internal static void CompleteSkillChoice(Theatre5AdventureData adventure) =>
        TransitionStatus(adventure, Theatre5AdventureStatus.Shopping);

    internal static void RequireStatus(Theatre5AdventureData adventure, Theatre5AdventureStatus expected, int errorCode) =>
        Require(ReadStatus(adventure) == expected, errorCode);

    internal static void RequireStatus(Theatre5AdventureData adventure, Theatre5AdventureStatus first, Theatre5AdventureStatus second, int errorCode)
    {
        Theatre5AdventureStatus status = ReadStatus(adventure);
        Require(status == first || status == second, errorCode);
    }

    internal static void RequireNotInBattleOrMatch(Theatre5AdventureData adventure, int errorCode = 20280006) =>
        Require(ReadStatus(adventure) is not (Theatre5AdventureStatus.PvpMatched or Theatre5AdventureStatus.InBattle), errorCode);

    internal static Theatre5SkillChoiceData RequireSkillChoice(Theatre5AdventureData adventure, int errorCode = 20281001)
    {
        Require(ReadStatus(adventure) == Theatre5AdventureStatus.SkillChoice && adventure.SkillChoiceData is not null, errorCode);
        return adventure.SkillChoiceData!;
    }

    internal static Theatre5AdventureStatus ExpectedPreBattleStatus(Theatre5Mode mode) =>
        mode == Theatre5Mode.Pvp ? Theatre5AdventureStatus.PvpMatched : Theatre5AdventureStatus.Shopping;

    internal static int ConfigInt(string key, int index = 0) => Convert.ToInt32(
        Rows<Theatre5ConfigTable>().Single(row => row.Key == key).Values[index], CultureInfo.InvariantCulture);

    private static bool FeatureAvailable(Session session) => Rows<FunctionalOpenTable>()
        .Single(row => row.Id == 10491).Condition.Where(id => id > 0).All(id => IsConditionMet(session, id));

    internal static void EnsureAvailable(Session session, Theatre5Mode? requiredMode = null)
    {
        Require(FeatureAvailable(session), 20280001);
        var data = session.player.Theatre5.Data;
        Require(data.ActivityId > 0, 20280001);
        Theatre5Mode mode = CurrentMode(data);
        if (requiredMode.HasValue) Require(mode == requiredMode.Value, 20280006);
        // Local calendar authorization is limited to 34/35/46401; no other season is opened.
        var activity = Rows<Theatre5ActivityTable>().Single(row => row.Id == data.ActivityId);
        Require(Convert.ToInt32(activity.TimeId, CultureInfo.InvariantCulture) == 46401, 20280001);
    }

    internal static void PrepareLogin(Session session)
    {
        ResumePending(session, forLogin: true);
        Mutation m = new(session);
        m.State.RequestReceipts.Clear();
        if (FeatureAvailable(session))
        {
            if (m.State.Epoch == 0) m.State.Epoch = 1;
            if (m.Data.ActivityId == 0)
                m.Data.ActivityId = Rows<Theatre5ActivityTable>().Single(row => row.TimeId == 46401).Id;
            if (m.Data.PvpType == 0) SetMode(m.Data, Theatre5Mode.Pve);
            // PvpCondition is authored zero for all playable rows; membership does not grant account characters.
            foreach (var character in Rows<Theatre5CharacterTable>().Where(row => row.Priority > 0))
            {
                int rating = ConfigInt("InitRating");
                m.Data.Characters.TryAdd(character.Id, new Theatre5PvpCharacter
                {
                    Id = character.Id, Rating = rating, FashionId = character.FashionIds[0],
                    RankProtectNum = RankForRating(rating).RankProtect
                });
            }
            InitializePveState(m);
            if (m.Data.PvpAdventureData is { } pvp)
            {
                m.State.PvpInitialRating ??= pvp.NormalOriginRating;
                if (ReadStatus(pvp) == Theatre5AdventureStatus.PvpExtraChoice) pvp.NormalOriginRating = ProjectPvpFinish(m).Rating;
            }
            if (m.Data.PvpAdventureData is { ShopData: null, SkillChoiceData: null } pendingPvp
                && ReadStatus(pendingPvp) == Theatre5AdventureStatus.Initialized)
            {
                // InitGame and EnterShop are separate client calls. Only fresh login closes a
                // disconnected half-step; live Init must not push into the not-yet-created adventure.
                int selectedMode = m.Data.PvpType;
                SetMode(m.Data, Theatre5Mode.Pvp);
                EnterShop(m);
                m.Data.PvpType = selectedMode;
            }
            RecoverPendingBoxes(m);
            // Fresh activity hydration replaces these transient mode pushes. Never do this on a live RPC.
            m.Pushes.Clear();
        }
        Persist(m, string.Empty, string.Empty, null);
    }

    internal static NotifyTheatre5ActivityData BuildLoginData(Session session) =>
        new() { Theatre5DataDb = Clone(session.player.Theatre5.Data) };

    internal static Theatre5AdventureData Adventure(Mutation m)
    {
        Theatre5AdventureData? adventure = TryGetAdventure(m.Data);
        Require(adventure is not null, 20280007);
        return adventure;
    }

    internal static Theatre5AdventureData InitializeAdventure(Mutation m, Theatre5Mode mode, int characterId)
    {
        Require(TryReadMode(m.Data.PvpType, out Theatre5Mode activeMode) && mode == activeMode, 20280006);
        Require(mode == Theatre5Mode.Pvp ? m.Data.Characters.ContainsKey(characterId) : m.Data.PveCharacters.ContainsKey(characterId),
            mode == Theatre5Mode.Pvp ? 20280002 : 20282021);
        Theatre5AdventureData adventure;
        m.State.RunId = checked(m.State.RunId + 1);
        if (mode == Theatre5Mode.Pvp)
        {
            m.State.PvpRunId = m.State.RunId;
            m.State.PvpAttempt = null;
            m.State.PvpOpponent = null;
            m.State.PvpOpponentPlayerId = m.State.PvpOpponentRobotId = m.State.PvpOpponentRating = 0;
            m.State.PvpWinCount = m.State.PvpLoseCount = m.State.PvpDrawCount = 0;
            m.State.PvpContinueWin = m.State.PvpContinueLose = 0;
            m.State.PvpProcessRating = 0;
            m.State.PvpInitialRating = m.Data.Characters[characterId].Rating;
            m.Data.PvpChooseMissionBounty.Clear();
            adventure = m.Data.PvpAdventureData = new()
            {
                NormalOriginRating = m.Data.Characters[characterId].Rating
            };
        }
        else
        {
            m.State.PveRunId = m.State.RunId;
            m.State.PveAttempt = null;
            m.Data.PveChooseMissionBounty.Clear();
            adventure = m.Data.PveAdventureData = new();
        }
        adventure.CharacterId = characterId;
        TransitionStatus(adventure, Theatre5AdventureStatus.Initialized);
        adventure.RoundNum = 1;
        adventure.Version = mode == Theatre5Mode.Pve ? ConfigInt("PveVersion") : m.Data.ActivityId;
        adventure.Health = ConfigInt(mode == Theatre5Mode.Pvp ? "PvpHealth" : "PveHealth");
        adventure.CharacterLv = 1;
        adventure.CharacterExp = ConfigInt("CharacterInitExp");
        InitializeBag(m, adventure);
        if (mode == Theatre5Mode.Pvp) InitializeProgression(m);
        return adventure;
    }

    [RequestPacketHandler("PveOrPvpChangeRequest")]
    public static void PveOrPvpChange(Session session, Packet.Request packet) =>
        Handle<PveOrPvpChangeRequest, PveOrPvpChangeResponse>(session, packet, (m, request, response) =>
        {
            EnsureAvailable(session);
            // Native authorization remains bound to its own run; switching never clears either run.
            SetMode(m.Data, CurrentMode(m.Data) == Theatre5Mode.Pvp ? Theatre5Mode.Pve : Theatre5Mode.Pvp);
        });

    [RequestPacketHandler("Theatre5CharacterSkinSetRequest")]
    public static void Theatre5CharacterSkinSet(Session session, Packet.Request packet) =>
        Handle<Theatre5CharacterSkinSetRequest, Theatre5CharacterSkinSetResponse>(session, packet, (m, request, response) =>
        {
            EnsureAvailable(session);
            Theatre5Mode mode = CurrentMode(m.Data);
            var config = Rows<Theatre5CharacterTable>().SingleOrDefault(row => row.Id == request.CharacterId && row.Priority > 0);
            Require(config is not null, 20280004);
            Require(mode == Theatre5Mode.Pvp ? m.Data.Characters.ContainsKey(request.CharacterId)
                : m.Data.PveCharacters.ContainsKey(request.CharacterId), 20280002);
            Require(config.FashionIds.Contains(request.FashionId), 20280004);
            Require(Rows<Theatre5CharacterFashionTable>().Any(row => row.Id == request.FashionId), 20280004);
            // Theatre5 story coatings are free inside this mode; this does not grant account fashions.
            if (mode == Theatre5Mode.Pvp) m.Data.Characters[request.CharacterId].FashionId = request.FashionId;
            else m.Data.PveCharacters[request.CharacterId].FashionId = request.FashionId;
        });
}
