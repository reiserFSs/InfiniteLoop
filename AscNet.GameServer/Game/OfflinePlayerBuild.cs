using System.Net.Sockets;
using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.fashion;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.GameServer.Game;

/// <summary>
/// The database tool's build-up steps for a player who is not in the game: the same steps the in-game commands take
/// (<see cref="PlayerBuild"/>), run on the player's saved data, saved, and journaled in the tool's history document by
/// document so each can be undone. Callers run these only while nobody is playing (see <see cref="DbMaintenance"/>).
/// </summary>
public static class OfflinePlayerBuild
{
    /// <summary>What a step changed, for the page to say.</summary>
    public sealed record Outcome(int Changed, int Documents);

    public static Outcome MaxCharacters(long uid, uint? characterId) => Run(uid, $"player {uid}: " +
        (characterId is null ? "max all characters" : $"max character {characterId}"), session =>
    {
        List<CharacterData> targets = characterId is null
            ? session.character.Characters.ToList()
            : [session.character.Characters.Find(row => row.Id == characterId)
                ?? throw new EditRejected("not-owned", $"Player {uid} has no character {characterId}.")];
        List<int> newGatherIds = [];
        foreach (CharacterData character in targets)
        {
            PlayerBuild.MaxProgress(session, character, newGatherIds);
            PlayerBuild.MaxSkills(session, character, editing: true);
        }
        bool headsChanged = EvolutionHeadPortraitModule.ReconcileOwnedCharacters(session);
        session.character.SaveChecked();
        if (newGatherIds.Count > 0 || headsChanged)
            session.player.SaveChecked();
        return targets.Count;
    });

    public static Outcome AddAllCharacters(long uid) => Run(uid, $"player {uid}: add all characters", session =>
    {
        int before = session.character.Characters.Count;
        RewardApplicationResult result = PlayerBuild.AddMissingCharacters(session);
        session.inventory.SaveChecked();
        session.character.SaveChecked();
        if (result.DormFurnitureChanged || result.GatherRewardIds.Count > 0 || result.HeadPortraitData.Heads.Count > 0)
            session.player.SaveChecked();
        return session.character.Characters.Count - before;
    });

    public static Outcome MaxEquips(long uid, uint? equipId) => Run(uid, $"player {uid}: " +
        (equipId is null ? "max all equipment" : $"max equipment {equipId}"), session =>
    {
        List<EquipData> equips = equipId is null
            ? session.character.Equips.ToList()
            : [session.character.Equips.Find(row => row.Id == equipId)
                ?? throw new EditRejected("not-owned", $"Player {uid} has no equipment {equipId}.")];
        if (equips.Count == 0)
            return 0;
        PlayerBuild.MaxEquips(session, equips, out _, editing: true);
        session.character.SaveChecked();
        return equips.Count;
    });

    public static Outcome AddAllEquips(long uid) => Run(uid, $"player {uid}: add all equipment", session =>
    {
        List<EquipData> added = PlayerBuild.AddMissingEquips(session);
        if (added.Count > 0)
            session.character.SaveChecked();
        return added.Count;
    });

    /// <summary>Fills every item up to the bulk target; balances already above it stay as they are, and coatings unlock.</summary>
    public static Outcome AddAllItems(long uid) => Run(uid, $"player {uid}: add all items", session =>
    {
        // A grant is not spending: keep the totals that spending events count from.
        Dictionary<string, long> spent = new(session.inventory.SpentTotals);
        PlayerBuild.ItemGrant grant = PlayerBuild.AddAllItems(session, 0, useMaxCount: true, neverLower: true);
        session.inventory.SpentTotals = spent;
        session.inventory.SaveChecked();
        if (grant.WeaponFashions.Count > 0)
            session.character.SaveChecked();
        return grant.Items.Count + grant.WeaponFashions.Count;
    });

    /// <summary>Unlocks the weapon fashion a coating item stands for (a timed one becomes permanent).</summary>
    public static Outcome UnlockCoating(long uid, int itemId) => Run(uid, $"player {uid}: coating {itemId} unlocked", session =>
    {
        List<WeaponFashionData> changed = [];
        bool? unlocked = PlayerBuild.UnlockWeaponCoating(session, itemId, grant: true, changed);
        if (unlocked is null)
            throw new EditRejected("bad-item", $"Item {itemId} is not a weapon coating.");
        if (unlocked == true)
            session.character.SaveChecked();
        return unlocked == true ? 1 : 0;
    });

    /// <summary>Unlocks a character fashion, and the portrait that comes with it, as a reward would.</summary>
    public static Outcome UnlockFashion(long uid, int fashionId) => Run(uid, $"player {uid}: fashion {fashionId} unlocked", session =>
    {
        if (!TableReaderV2.Parse<FashionTable>().Any(row => row.Id == fashionId))
            throw new EditRejected("bad-fashion", $"There is no fashion {fashionId}.");
        List<HeadPortraitList> heads = [];
        bool changed = RewardHandler.UnlockFashionReward(fashionId, session, null, heads);
        if (changed)
            session.character.SaveChecked();
        if (heads.Count > 0)
            session.player.SaveChecked();
        return changed ? 1 : 0;
    });

    /// <summary>
    /// Loads the player's saved data into a session that is never connected (nothing is sent anywhere), runs the step under
    /// the player's operation lock and journals the documents it changed.
    /// </summary>
    internal static Outcome Run(long uid, string note, Func<Session, int> step) => Run(uid, note, [], step);

    /// <summary>
    /// As <see cref="Run(long, string, Func{Session, int})"/>, also journaling other players' documents that the step
    /// changes (a friendship ends on both sides).
    /// </summary>
    internal static Outcome Run(long uid, string note, IReadOnlyList<(string Collection, ObjectId Id)> others, Func<Session, int> step)
    {
        lock (Session.GetPlayerOperationLock(uid))
        {
            Session session = Load(uid, out Player player, out Character character, out Inventory inventory, out TcpClient unconnected);
            using TcpClient socket = unconnected;
            int changed = 0;
            // The stage document holds story mission claims; it is journaled when the player has one.
            List<(string Collection, ObjectId Id)> documentsToJournal =
                [("players", player.Id), ("characters", character.Id), ("inventory", inventory.Id), .. others];
            if (session.stage.Id != ObjectId.Empty)
                documentsToJournal.Add(("stages", session.stage.Id));
            int documents = PlayerEditor.JournalDocuments(note, documentsToJournal, () =>
                {
                    try
                    {
                        changed = step(session);
                    }
                    catch (PlayerBuildException ex)
                    {
                        throw new EditRejected("not-allowed", ex.Message);
                    }
                });
            return new Outcome(changed, documents);
        }
    }

    /// <summary>Reads the player's saved data through a session that is never connected; nothing is saved.</summary>
    internal static T Read<T>(long uid, Func<Session, T> read)
    {
        lock (Session.GetPlayerOperationLock(uid))
        {
            Session session = Load(uid, out _, out _, out _, out TcpClient unconnected);
            using TcpClient socket = unconnected;
            return read(session);
        }
    }

    /// <summary>
    /// Runs <paramref name="read"/> on the player's saved data inside a dry run (every save of the player's documents writes
    /// nothing), under the player's operation lock like every other step, so it never runs the game's code for that player
    /// beside an edit. Skipped when an edit holds the lock: it only warms the game's tables and code before a screen needs
    /// them, and what <paramref name="read"/> changes is thrown away.
    /// </summary>
    internal static void Warm(long uid, Action<Session> read)
    {
        object gate = Session.GetPlayerOperationLock(uid);
        if (!Monitor.TryEnter(gate))
            return;
        try
        {
            using IDisposable dry = DryRun.Begin();
            Session session = Load(uid, out _, out _, out _, out TcpClient unconnected);
            using TcpClient socket = unconnected;
            read(session);
        }
        finally
        {
            Monitor.Exit(gate);
        }
    }

    static Session Load(long uid, out Player player, out Character character, out Inventory inventory, out TcpClient unconnected)
    {
        player = Player.TryFromPlayerId(uid) ?? throw new EditRejected("no-player", $"There is no player {uid}.");
        character = Character.collection.Find(Builders<Character>.Filter.Eq(x => x.Uid, uid)).FirstOrDefault()
            ?? throw new EditRejected("no-game-data", "This player has not entered the game yet, so there are no characters to change.");
        inventory = Inventory.collection.Find(Builders<Inventory>.Filter.Eq(x => x.Uid, uid)).FirstOrDefault()
            ?? throw new EditRejected("no-game-data", "This player has not entered the game yet, so there is no bag to change.");
        Stage stage = Stage.collection.Find(Builders<Stage>.Filter.Eq(x => x.Uid, uid)).FirstOrDefault()
            // A player with no stage document yet: the same empty shape the game starts from, never saved from here.
            ?? new Stage { Uid = uid, Stages = new(), Course = new(), FinishedTasks = new(), PrequelRewardedStages = new(), UnlockEvents = new() };

        unconnected = new();
        Session session = new($"dbtool:{uid}", unconnected);
        session.Authenticate(player, character, stage, inventory);
        return session;
    }
}
