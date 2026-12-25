using System.Net;
using System.Text.Json.Nodes;
using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.GameServer.Handlers;
using AscNet.SDKServer.Controllers;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Test
{
    internal partial class Program
    {
        /// <summary>
        /// Recovery paths that must never put back half an action or lose a backup: undo of an action the history only
        /// partly keeps, and a restore of the oldest automatic backup.
        /// </summary>
        private static async Task ValidateDbToolRecovery(IMongoDatabase db, string scratch)
        {
            db.Client.DropDatabase(db.DatabaseNamespace.DatabaseName);
            IMongoCollection<BsonDocument> docs = db.GetCollection<BsonDocument>("inventory");
            docs.InsertMany(Enumerable.Range(0, 600).Select(i => new BsonDocument { { "_id", i }, { "uid", 1L }, { "Count", 0L } }));

            void SetCount(int id, long count)
            {
                BsonDocument doc = docs.Find(new BsonDocument("_id", id)).First();
                doc["Count"] = count;
                DocumentEditor.Save(db, "inventory", id, doc);
            }
            ObjectId NewestEntry() => DocumentEditor.History(db, 1)[0]["_id"].AsObjectId;
            void ExpectGroupChanged(ObjectId entry, string name)
            {
                string? code = null;
                try
                {
                    DocumentEditor.Undo(db, entry);
                }
                catch (EditRejected ex)
                {
                    code = ex.Code;
                }
                AssertEqual("group-changed", code, name);
            }

            // One action that changes more documents than the history keeps: its first changes are gone from the history,
            // so undoing it would put back only the last 500 documents.
            using (DocumentEditor.BeginGroup())
                for (int i = 0; i < 600; i++)
                    SetCount(i, 1);
            ExpectGroupChanged(NewestEntry(), "an action larger than the history is not undone in part");
            AssertEqual(600L, docs.CountDocuments(new BsonDocument("Count", 1L)), "nothing was put back");

            // A small action whose first change ages out of the history while its second is still listed.
            using (DocumentEditor.BeginGroup())
            {
                SetCount(0, 2);
                SetCount(1, 2);
            }
            ObjectId pair = NewestEntry();
            for (int i = 2; i < 501; i++)
                SetCount(i, 3);
            ExpectGroupChanged(pair, "an action that lost part of its history is not undone in part");
            AssertEqual(2L, docs.Find(new BsonDocument("_id", 1)).First()["Count"].ToInt64(), "its remaining document keeps the action's value");

            // A whole action still in the history is undone as before.
            using (DocumentEditor.BeginGroup())
            {
                SetCount(598, 4);
                SetCount(599, 4);
            }
            DocumentEditor.Undo(db, NewestEntry());
            AssertEqual(1L, docs.Find(new BsonDocument("_id", 599)).First()["Count"].ToInt64(), "a complete action is still undone");
            AssertEqual(1L, docs.Find(new BsonDocument("_id", 598)).First()["Count"].ToInt64(), "a complete action is undone whole");

            // An undo puts all of an action's documents back or none: when one of them can no longer go back (another
            // account took the user name it had), the others stay as they are too.
            IMongoCollection<BsonDocument> accounts = db.GetCollection<BsonDocument>("accounts");
            accounts.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(new BsonDocument("username", 1), new CreateIndexOptions { Unique = true }));
            accounts.InsertMany([new BsonDocument { { "_id", 1 }, { "username", "left" } }, new BsonDocument { { "_id", 2 }, { "username", "stays" }, { "n", 1 } }]);
            using (DocumentEditor.BeginGroup())
            {
                DocumentEditor.Delete(db, "accounts", 1);
                DocumentEditor.Save(db, "accounts", 2, new BsonDocument { { "_id", 2 }, { "username", "stays" }, { "n", 2 } });
            }
            ObjectId conflicted = NewestEntry();
            accounts.InsertOne(new BsonDocument { { "_id", 3 }, { "username", "left" } });
            string? undoCode = null;
            try
            {
                DocumentEditor.Undo(db, conflicted);
            }
            catch (EditRejected ex)
            {
                undoCode = ex.Code;
            }
            AssertEqual("changed-since", undoCode, "an undo that cannot put every document back is refused");
            AssertEqual(2, accounts.Find(new BsonDocument("_id", 2)).First()["n"].ToInt32(), "no document of the action was put back");
            AssertEqual(false, accounts.Find(new BsonDocument("_id", 1)).Any(), "the removed account stays removed");
            accounts.DeleteOne(new BsonDocument("_id", 3));
            DocumentEditor.Undo(db, conflicted);
            AssertEqual(1, accounts.Find(new BsonDocument("_id", 2)).First()["n"].ToInt32(), "once nothing conflicts, the undo goes through whole");

            // Restoring the oldest automatic backup takes another backup first; making room must not delete the one being
            // restored.
            string directory = Path.Combine(scratch, "recovery-backups");
            db.DropCollection(DocumentEditor.HistoryCollection);
            docs.UpdateMany(FilterDefinition<BsonDocument>.Empty, new BsonDocument("$set", new BsonDocument("Count", 7L)));
            BackupInfo oldest = await DatabaseBackups.CreateAsync(db, directory, "before-import");
            docs.UpdateMany(FilterDefinition<BsonDocument>.Empty, new BsonDocument("$set", new BsonDocument("Count", 8L)));
            for (int i = 1; i < DatabaseBackups.KeepAutomatic; i++)
                await DatabaseBackups.CreateAsync(db, directory, "before-import");
            AssertEqual(DatabaseBackups.KeepAutomatic, DatabaseBackups.List(directory).Count, "the folder is full of automatic backups");
            await DatabaseArchive.ImportAsync(db, oldest.Path, directory);
            AssertEqual(600L, docs.CountDocuments(new BsonDocument("Count", 7L)), "the oldest backup is restored");
            AssertEqual(true, File.Exists(oldest.Path), "the restored backup is still there");
            db.Client.DropDatabase(db.DatabaseNamespace.DatabaseName);
        }

        /// <summary>
        /// After a tool write the game reads the guild membership from the database again: a player the tool adds to a guild
        /// sees the guild at the next login, not after a server restart.
        /// </summary>
        private static async Task ValidateDbToolGameCaches()
        {
            long uid = 1_910_000_000 + Random.Shared.Next(1, 1_000_000);
            long leader = uid + 1;
            await using DbToolProbe t = await DbToolProbe.Start(uid, "dbtool-caches");
            Guild guild = Guild.ReserveCreation(new Guild
            {
                Name = "C" + Guid.NewGuid().ToString("N")[..7],
                LeaderId = leader,
                Level = 1,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                MaxMembers = 30,
                Option = 2,
                MinLevel = 1,
            });
            t.OnDispose(() =>
            {
                Guild.collection.DeleteOne(g => g.Id == guild.Id);
                // Later checks read the history by note; this raw save journals none.
                t.Db.GetCollection<BsonDocument>(DocumentEditor.HistoryCollection).DeleteMany(new BsonDocument { { "collection", "guilds" }, { "doc_id", guild.Id } });
                GuildModule.InvalidateMembershipCache();
            });
            guild.Active = true;
            guild.CreationReserved = false;
            guild.MemberIds = [leader];
            guild.Normalize();
            Guild.collection.ReplaceOne(g => g.Id == guild.Id, guild);
            GuildModule.InvalidateMembershipCache();
            AssertEqual(true, GuildModule.FindMembership(uid) is null, "the player starts outside the guild (and the game remembers that)");

            BsonDocument raw = t.Db.GetCollection<BsonDocument>("guilds").Find(new BsonDocument("_id", guild.Id)).First();
            BsonDocument edited = raw.DeepClone().AsBsonDocument;
            edited["member_ids"] = new BsonArray { raw["member_ids"][0], new BsonInt64(uid) };
            (HttpStatusCode status, JsonNode answer) = await t.Send(HttpMethod.Post, "/doc", new JsonObject
            {
                ["c"] = "guilds",
                ["id"] = DocumentEditor.ToJson(raw["_id"]),
                ["version"] = DataTree.Version(raw),
                ["json"] = DocumentEditor.ToJson(edited),
            }, addUid: false);
            AssertEqual(HttpStatusCode.OK, status, "the raw editor saves the guild: " + answer.ToJsonString());
            AssertEqual(guild.Id, GuildModule.FindMembership(uid)?.Id, "the game sees the membership the tool added");
        }
    }
}
