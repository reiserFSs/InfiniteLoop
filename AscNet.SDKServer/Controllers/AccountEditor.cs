using AscNet.Common.Database.Transfer;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>What deleting an account removed, and the backup taken just before.</summary>
    public sealed record AccountDeletion(long Uid, string Username, string Backup, IReadOnlyDictionary<string, long> Removed);

    /// <summary>
    /// Deletes a player's account from the database tool, the same way the Android launcher does
    /// (<c>Android/launcher/.../PlayerAccounts.java</c>): the account is marked <c>deletion_pending</c> first, so a
    /// half-finished deletion never leaves a usable login, then everything owned by the uid goes and other players'
    /// friend lists, gift records and dorm visits stop naming it. A whole-database backup is taken first; that backup
    /// is the way back. Callers run this only while nobody is playing.
    /// </summary>
    public static class AccountEditor
    {
        public const string BackupReason = "before-delete-account";
        public const string HistoryAction = "delete-account";

        /// <summary>Documents keyed by the player's uid in a <c>uid</c> field.</summary>
        private static readonly string[] OwnedByUidField = { "characters", "inventory", "stages", "boss_activity_stories" };

        /// <summary>Documents whose <c>_id</c> is the player's uid.</summary>
        private static readonly string[] OwnedById = { "big_world_mainline_data", "commander_data", "race_data" };

        /// <summary>Personal leaderboard rows (team rankings such as DLC Relink keep the team's record).</summary>
        private static readonly string[] Rankings = { "boss_inshot_rank_entries", "transfinite_tower_rank_entries", "same_color_game_rank_entries" };

        private static readonly string[] SocialLists = { "Friends", "Applications", "Remarks", "Blocked", "Refused", "Deleted" };

        private static FilterDefinition<BsonDocument> PlayerFilter(long uid) => Builders<BsonDocument>.Filter.Or(
            Builders<BsonDocument>.Filter.Eq("player_data._id", uid), Builders<BsonDocument>.Filter.Eq("player_data.Id", uid));

        /// <summary>
        /// Checks that the account can go, takes the backup, then deletes. <paramref name="confirm"/> must be the
        /// account's user name exactly, as the page asks the player to type it.
        /// </summary>
        public static async Task<AccountDeletion> DeleteAsync(IMongoDatabase db, long uid, string? confirm, string backupDirectory, CancellationToken ct = default)
        {
            IMongoCollection<BsonDocument> accounts = db.GetCollection<BsonDocument>("accounts");
            BsonDocument account = accounts.Find(new BsonDocument("uid", uid)).FirstOrDefault()
                ?? throw new EditRejected("no-account", $"There is no account {uid}.");
            string username = account.GetValue("username", "").ToString() ?? "";
            if (string.IsNullOrEmpty(confirm) || !string.Equals(confirm, username, StringComparison.Ordinal))
                throw new EditRejected("confirm-mismatch", "Type the account's user name exactly to delete it.");
            if (SelectedAndroidUid(db) == uid)
                throw new EditRejected("selected-account", "This is the account the phone plays with; switch to another account in the launcher first.");
            if (InGuild(db, uid))
                throw new EditRejected("in-guild", "This player is in a guild or has a guild request open; leave the guild in the game first.");

            BackupInfo backup = await DatabaseBackups.CreateAsync(db, backupDirectory, BackupReason, ct);

            if (accounts.UpdateOne(new BsonDocument { { "_id", account["_id"] }, { "uid", uid } },
                    new BsonDocument("$set", new BsonDocument("deletion_pending", true))).MatchedCount != 1)
                throw new EditRejected("no-account", "The account disappeared before it could be deleted.");

            Dictionary<string, long> removed = new();
            BsonDocument pull = new();
            foreach (string field in SocialLists)
                pull["social." + field] = new BsonDocument("k", uid);
            pull["chat_social.GiftSentDays"] = new BsonDocument("k", uid);
            pull["chat_social.Gifts"] = new BsonDocument("SenderId", uid);
            pull["dorm.visits"] = new BsonDocument("player_id", uid);
            removed["players (mentions)"] = db.GetCollection<BsonDocument>("players")
                .UpdateMany(Builders<BsonDocument>.Filter.Not(PlayerFilter(uid)), new BsonDocument("$pull", pull)).ModifiedCount;
            foreach (string name in Rankings)
                removed[name] = db.GetCollection<BsonDocument>(name).DeleteMany(new BsonDocument("player_id", uid)).DeletedCount;
            foreach (string name in OwnedByUidField)
                removed[name] = db.GetCollection<BsonDocument>(name).DeleteMany(new BsonDocument("uid", uid)).DeletedCount;
            foreach (string name in OwnedById)
                removed[name] = db.GetCollection<BsonDocument>(name).DeleteMany(new BsonDocument("_id", uid)).DeletedCount;
            removed["players"] = db.GetCollection<BsonDocument>("players").DeleteMany(PlayerFilter(uid)).DeletedCount;
            removed["accounts"] = accounts.DeleteOne(new BsonDocument { { "_id", account["_id"] }, { "deletion_pending", true } }).DeletedCount;

            // The history shows the deletion and names the backup; a single document could not put it back, so Undo
            // refuses this entry and the page offers the backup instead.
            BsonDocument summary = new() { { "_id", account["_id"] }, { "uid", uid }, { "username", username } };
            DocumentEditor.Record(db, HistoryAction, "accounts", account["_id"], summary, null,
                $"UID {uid} ({username}) deleted; backup {backup.Name}");
            return new AccountDeletion(uid, username, backup.Name, removed);
        }

        private static long? SelectedAndroidUid(IMongoDatabase db)
        {
            BsonDocument? selected = db.GetCollection<BsonDocument>("android_settings").Find(new BsonDocument("_id", "selected_account")).FirstOrDefault();
            return selected?.GetValue("uid", BsonNull.Value) is { IsNumeric: true } value ? value.ToInt64() : null;
        }

        /// <summary>
        /// A guild keeps the player in many places (members, applications, invites, boss and war records, leadership);
        /// rather than rewrite a guild here, the tool asks the player to leave it in the game.
        /// </summary>
        private static bool InGuild(IMongoDatabase db, long uid)
        {
            FilterDefinitionBuilder<BsonDocument> f = Builders<BsonDocument>.Filter;
            return db.GetCollection<BsonDocument>("guilds").Find(f.Or(
                f.Eq("member_ids", uid), f.Eq("leader_id", uid), f.Eq("members.k", uid), f.Eq("applications.player_id", uid),
                f.Eq("Invites.PlayerId", uid), f.Eq("pending_operation.ActorId", uid))).Any();
        }
    }
}
