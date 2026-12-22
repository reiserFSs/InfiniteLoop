using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>One collection inside a player archive.</summary>
    public sealed record PlayerArchiveCollection(string Name, int Count, string Sha256);

    /// <summary>The description at the start of a player archive.</summary>
    public sealed record PlayerArchiveManifest(string Format, int Version, long Uid, string Username, string? Name, long? Level,
        string Platform, DateTime CreatedUtc, List<PlayerArchiveCollection> Collections);

    /// <summary>What bringing a player in did.</summary>
    public sealed record PlayerImportResult(string Mode, long Uid, string Username, long SourceUid, string? Name, int Documents, int Replaced, string Backup);

    /// <summary>
    /// One player's save as a file (<c>.ilplayer</c>): the account and every document the server keeps for that player, so a
    /// save can move between installs (phone and PC) without replacing the whole database. Bringing it in either makes a new
    /// player (a new uid and sign-in token, the same password) or replaces the game data of an existing player (that
    /// player keeps their own account). Ids are rewritten to the uid it lands on; links to other players of the old install
    /// (friends, requests, gifts, dorm visits, a mentor) are cleared, because those uids mean other people here; personal
    /// leaderboard rows stay with the install they were earned on. Like a whole-database import, the file is checked first,
    /// a backup of the whole database is taken, and every document is journaled, so the history can undo it.
    /// </summary>
    public static class PlayerArchive
    {
        public const string Format = "cradle-player-archive";
        public const int Version = 1;
        public const string Extension = ".ilplayer";
        public const string ManifestEntry = "manifest.json";
        public const string BackupReason = "before-player-import";
        public const long MaxBytes = 256L * 1024 * 1024;
        private const int MaxDocuments = 200_000;

        /// <summary>Leaderboard rows belong to the install's own boards; they are neither saved nor brought in.</summary>
        private static readonly HashSet<string> Skipped = new(StringComparer.Ordinal)
            { "boss_inshot_rank_entries", "transfinite_tower_rank_entries", "same_color_game_rank_entries" };

        /// <summary>Documents whose <c>_id</c> is the uid.</summary>
        private static readonly HashSet<string> IdIsUid = new(StringComparer.Ordinal) { "commander_data", "big_world_mainline_data", "race_data" };

        /// <summary>Fields that name the player itself wherever they appear (values equal to the old uid only).</summary>
        private static readonly HashSet<string> SelfKeys = new(StringComparer.Ordinal) { "uid", "Uid", "player_id", "PlayerId", "playerId", "owner_id", "OwnerId" };

        private static readonly string[] SocialLists = { "Friends", "Applications", "Remarks", "Blocked", "Refused", "Deleted" };

        private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

        private static string EntryName(string collection) => "collections/" + collection + ".bson";

        public static IEnumerable<(string Name, Type Model, FilterDefinition<BsonDocument> Filter)> Collections(long uid) =>
            DataTree.Owned(uid).Where(c => !Skipped.Contains(c.Name));

        // ---- saving ----

        /// <summary>The player's archive, with the file name to offer. Callers hold the write lock with the game closed.</summary>
        public static (byte[] Bytes, string FileName) Export(IMongoDatabase db, long uid)
        {
            BsonDocument account = db.GetCollection<BsonDocument>("accounts").Find(new BsonDocument("uid", uid)).FirstOrDefault()
                ?? throw new EditRejected("no-account", $"There is no account {uid}.");
            using MemoryStream buffer = new();
            List<PlayerArchiveCollection> written = new();
            string? name = null;
            long? level = null;
            using (ZipArchive zip = new(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach ((string collection, _, FilterDefinition<BsonDocument> filter) in Collections(uid))
                {
                    List<BsonDocument> docs = db.GetCollection<BsonDocument>(collection).Find(filter).Sort(new BsonDocument("_id", 1)).ToList();
                    if (docs.Count == 0)
                        continue;
                    using MemoryStream bytes = new();
                    foreach (BsonDocument doc in docs)
                    {
                        // A sign-in token is this install's; the place it lands makes a new one.
                        if (collection is "accounts" or "players")
                            doc.Remove("token");
                        if (collection == "players" && doc.GetValue("player_data", BsonNull.Value) is BsonDocument data)
                        {
                            name = data.GetValue("Name", BsonNull.Value) is { IsString: true } n ? n.AsString : null;
                            level = data.GetValue("Level", BsonNull.Value) is { IsNumeric: true } l ? l.ToInt64() : null;
                        }
                        byte[] raw = doc.ToBson();
                        bytes.Write(raw, 0, raw.Length);
                    }
                    byte[] content = bytes.ToArray();
                    ZipArchiveEntry entry = zip.CreateEntry(EntryName(collection), CompressionLevel.Optimal);
                    using (Stream output = entry.Open())
                        output.Write(content, 0, content.Length);
                    written.Add(new PlayerArchiveCollection(collection, docs.Count, Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant()));
                }
                PlayerArchiveManifest manifest = new(Format, Version, uid, account.GetValue("username", "").ToString() ?? "", name, level,
                    DatabaseArchive.CurrentPlatform, DateTime.UtcNow, written);
                ZipArchiveEntry man = zip.CreateEntry(ManifestEntry, CompressionLevel.Optimal);
                using Stream manOut = man.Open();
                manOut.Write(JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
            }
            string file = $"cradle-player-{uid}-{DateTime.Now:yyyyMMdd-HHmmss}{Extension}";
            return (buffer.ToArray(), file);
        }

        // ---- reading ----

        /// <summary>Checks the whole file and returns its documents; nothing in the database is touched.</summary>
        public static (PlayerArchiveManifest Manifest, Dictionary<string, List<BsonDocument>> Documents) Read(byte[] archive)
        {
            try
            {
                using ZipArchive zip = new(new MemoryStream(archive, writable: false), ZipArchiveMode.Read);
                ZipArchiveEntry manEntry = zip.GetEntry(ManifestEntry) ?? throw new ArchiveException("This is not a player file (no manifest).");
                PlayerArchiveManifest manifest;
                using (Stream s = manEntry.Open())
                    manifest = JsonSerializer.Deserialize<PlayerArchiveManifest>(ReadAll(s, 1 << 20), Json)
                        ?? throw new ArchiveException("The player file's manifest is empty.");
                if (manifest.Format != Format)
                    throw new ArchiveException("This is not a player file.");
                if (manifest.Version > Version)
                    throw new ArchiveException("This player file was made by a newer version; update the server first.");
                if (manifest.Collections is null || manifest.Uid <= 0)
                    throw new ArchiveException("The player file's manifest is incomplete.");
                HashSet<string> allowed = Collections(manifest.Uid).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
                Dictionary<string, List<BsonDocument>> documents = new(StringComparer.Ordinal);
                int total = 0;
                foreach (PlayerArchiveCollection collection in manifest.Collections)
                {
                    if (collection is null || collection.Name is null || !allowed.Contains(collection.Name) || documents.ContainsKey(collection.Name))
                        throw new ArchiveException($"The player file lists a collection it may not hold ({collection?.Name}).");
                    ZipArchiveEntry entry = zip.GetEntry(EntryName(collection.Name)) ?? throw new ArchiveException($"{collection.Name} is missing from the file.");
                    byte[] content;
                    using (Stream s = entry.Open())
                        content = ReadAll(s, MaxBytes);
                    if (collection.Sha256 is null || !string.Equals(Convert.ToHexString(SHA256.HashData(content)), collection.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new ArchiveException($"{collection.Name} does not match its checksum; the file is damaged.");
                    List<BsonDocument> docs = Split(content, collection.Name);
                    if (docs.Count != collection.Count)
                        throw new ArchiveException($"{collection.Name} holds {docs.Count} documents, the manifest says {collection.Count}.");
                    total += docs.Count;
                    if (total > MaxDocuments)
                        throw new ArchiveException("The player file holds too many documents.");
                    documents[collection.Name] = docs;
                }
                if (!documents.TryGetValue("accounts", out List<BsonDocument>? accounts) || accounts.Count != 1)
                    throw new ArchiveException("The player file must hold exactly one account.");
                if (documents.TryGetValue("players", out List<BsonDocument>? players) && players.Count > 1)
                    throw new ArchiveException("The player file holds more than one player.");
                foreach ((string name, List<BsonDocument> docs) in documents)
                    foreach (BsonDocument doc in docs)
                        if (!BelongsTo(name, doc, manifest.Uid))
                            throw new ArchiveException($"A {name} document in the file belongs to another player.");
                return (manifest, documents);
            }
            catch (ArchiveException)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or FormatException or NotSupportedException
                                           or BsonSerializationException or ArgumentException or EndOfStreamException)
            {
                throw new ArchiveException("This file is not a readable player file: " + ex.Message);
            }
        }

        private static byte[] ReadAll(Stream source, long limit)
        {
            using MemoryStream output = new();
            byte[] buffer = new byte[1 << 16];
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > limit)
                    throw new ArchiveException("The player file is too large.");
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }

        private static List<BsonDocument> Split(byte[] content, string collection)
        {
            List<BsonDocument> docs = new();
            int offset = 0;
            while (offset < content.Length)
            {
                if (content.Length - offset < 5)
                    throw new ArchiveException($"{collection} ends in the middle of a document.");
                int length = BitConverter.ToInt32(content, offset);
                if (length < 5 || length > DatabaseArchive.MaxDocumentBytes || offset + length > content.Length)
                    throw new ArchiveException($"{collection} holds a document of an impossible size.");
                docs.Add(BsonSerializer.Deserialize<BsonDocument>(new ReadOnlyMemory<byte>(content, offset, length).ToArray()));
                offset += length;
            }
            return docs;
        }

        private static bool BelongsTo(string collection, BsonDocument doc, long uid) => collection switch
        {
            "players" => doc.GetValue("player_data", BsonNull.Value) is BsonDocument data
                && (data.GetValue("_id", BsonNull.Value) is { IsNumeric: true } a ? a.ToInt64() == uid
                    : data.GetValue("Id", BsonNull.Value) is { IsNumeric: true } b && b.ToInt64() == uid),
            "commander_data" or "big_world_mainline_data" or "race_data" => doc.GetValue("_id", BsonNull.Value) is { IsNumeric: true } id && id.ToInt64() == uid,
            _ => doc.GetValue("uid", BsonNull.Value) is { IsNumeric: true } owner && owner.ToInt64() == uid,
        };

        // ---- bringing in ----

        /// <summary>
        /// Brings the player in. <paramref name="mode"/> is <c>new</c> (a new player; <paramref name="username"/> or the
        /// file's own name) or <c>replace</c> (the game data of player <paramref name="target"/>). Callers hold the write lock
        /// with the game closed and inside a change group.
        /// </summary>
        public static async Task<PlayerImportResult> ImportAsync(IMongoDatabase db, byte[] archive, string mode, long? target, string? username,
            string backupDirectory, CancellationToken ct = default)
        {
            (PlayerArchiveManifest manifest, Dictionary<string, List<BsonDocument>> documents) = Read(archive);
            IMongoCollection<BsonDocument> accounts = db.GetCollection<BsonDocument>("accounts");
            long uid;
            string token;
            string accountName;
            BsonDocument? newAccount = null;
            if (mode == "new")
            {
                accountName = (username ?? manifest.Username ?? "").Trim();
                if (accountName.Length is < 1 or > 32 || accountName.Any(char.IsControl))
                    throw new EditRejected("bad-username", "The user name must be 1 to 32 characters.");
                if (accounts.Find(new BsonDocument("username", accountName)).Any())
                    throw new EditRejected("username-taken", $"The user name '{accountName}' is already used here; choose another.");
                uid = Account.AllocateUid();
                token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                newAccount = documents["accounts"][0].DeepClone().AsBsonDocument;
                newAccount["_id"] = ObjectId.GenerateNewId();
                newAccount["uid"] = SameType(newAccount.GetValue("uid", BsonNull.Value), uid);
                newAccount["username"] = accountName;
                newAccount["token"] = token;
                newAccount["deletion_pending"] = false;
            }
            else if (mode == "replace")
            {
                if (target is not long existing)
                    throw new EditRejected("missing", "'target' is required.");
                BsonDocument account = accounts.Find(new BsonDocument("uid", existing)).FirstOrDefault()
                    ?? throw new EditRejected("no-account", $"There is no account {existing}.");
                if (account.GetValue("deletion_pending", false).ToBoolean())
                    throw new EditRejected("no-account", $"Account {existing} is being deleted.");
                uid = existing;
                accountName = account.GetValue("username", "").ToString() ?? "";
                token = account.GetValue("token", BsonNull.Value) is { IsString: true } t ? t.AsString
                    : throw new EditRejected("bad-account", "That account has no sign-in token; sign in once in the game first.");
            }
            else
                throw new EditRejected("bad-import-mode", "'mode' is new or replace.");

            // Everything that will be written, rewritten to the new uid and checked against the server's own models first.
            Dictionary<string, Type> models = Collections(uid).ToDictionary(c => c.Name, c => c.Model, StringComparer.Ordinal);
            List<(string Collection, BsonDocument Doc)> incoming = new();
            foreach ((string collection, List<BsonDocument> docs) in documents)
            {
                if (collection == "accounts")
                    continue;
                foreach (BsonDocument source in docs)
                {
                    BsonDocument doc = Rewrite(collection, source, manifest.Uid, uid, token);
                    if (DataTree.LoadProblem(models[collection], doc) is { } problem)
                        throw new EditRejected("not-loadable", $"A {collection} document from the file would not load here: {problem}");
                    incoming.Add((collection, doc));
                }
            }
            if (newAccount is not null)
            {
                if (DataTree.LoadProblem(models["accounts"], newAccount) is { } problem)
                    throw new EditRejected("not-loadable", $"The account from the file would not load here: {problem}");
                incoming.Insert(0, ("accounts", newAccount));
            }

            BackupInfo backup = await DatabaseBackups.CreateAsync(db, backupDirectory, BackupReason, ct);

            // Replace: the player's own game data goes first (the account stays); rankings are left as they are.
            List<(string Collection, BsonDocument Doc)> removed = new();
            List<(string Collection, BsonDocument Doc)> added = new();
            string note = mode == "new" ? $"player {uid}: imported as a new player from UID {manifest.Uid}" : $"player {uid}: replaced by UID {manifest.Uid} from a file";
            try
            {
                if (mode == "replace")
                    foreach ((string collection, _, FilterDefinition<BsonDocument> filter) in Collections(uid))
                    {
                        if (collection == "accounts")
                            continue;
                        IMongoCollection<BsonDocument> c = db.GetCollection<BsonDocument>(collection);
                        foreach (BsonDocument doc in c.Find(filter).ToList())
                        {
                            c.DeleteOne(new BsonDocument("_id", doc["_id"]));
                            removed.Add((collection, doc));
                        }
                    }
                foreach ((string collection, BsonDocument doc) in incoming)
                {
                    db.GetCollection<BsonDocument>(collection).InsertOne(doc);
                    added.Add((collection, doc));
                }
            }
            catch (Exception ex) when (ex is MongoException)
            {
                // Put back what was there; the backup taken above is the last resort.
                foreach ((string collection, BsonDocument doc) in added)
                    db.GetCollection<BsonDocument>(collection).DeleteOne(new BsonDocument("_id", doc["_id"]));
                foreach ((string collection, BsonDocument doc) in removed)
                    db.GetCollection<BsonDocument>(collection).ReplaceOne(new BsonDocument("_id", doc["_id"]), doc, new ReplaceOptions { IsUpsert = true });
                throw new EditRejected("import-failed", $"The player could not be written ({ex.Message}); nothing was changed. Backup: {backup.Name}");
            }
            foreach ((string collection, BsonDocument doc) in removed)
                DocumentEditor.Record(db, "delete", collection, doc["_id"], doc, null, note);
            foreach ((string collection, BsonDocument doc) in added)
                DocumentEditor.Record(db, "insert", collection, doc["_id"], null, doc, note);
            return new PlayerImportResult(mode, uid, accountName, manifest.Uid, manifest.Name, added.Count, removed.Count, backup.Name);
        }

        /// <summary>A document from the file as it lands on <paramref name="uid"/>.</summary>
        internal static BsonDocument Rewrite(string collection, BsonDocument source, long oldUid, long uid, string token)
        {
            BsonDocument doc = source.DeepClone().AsBsonDocument;
            BsonValue id = doc.GetValue("_id", BsonNull.Value);
            if (IdIsUid.Contains(collection))
                doc["_id"] = SameType(id, uid);
            else if (id.IsObjectId)
                doc["_id"] = ObjectId.GenerateNewId();
            else if (id.IsString && collection == "boss_activity_stories" && id.AsString.StartsWith(oldUid + ":", StringComparison.Ordinal))
                doc["_id"] = uid + id.AsString[oldUid.ToString().Length..];
            ReplaceSelf(doc, oldUid, uid);
            if (collection == "players")
            {
                doc["token"] = token;
                if (doc.GetValue("player_data", BsonNull.Value) is BsonDocument data)
                    foreach (string key in new[] { "_id", "Id" })
                        if (data.GetValue(key, BsonNull.Value) is { IsNumeric: true } value && value.ToInt64() == oldUid)
                            data[key] = SameType(value, uid);
                // Other players of the old install are other people here.
                if (doc.GetValue("social", BsonNull.Value) is BsonDocument social)
                    foreach (string list in SocialLists)
                        if (social.Contains(list) && social[list].IsBsonArray)
                            social[list] = new BsonArray();
                if (doc.GetValue("chat_social", BsonNull.Value) is BsonDocument chat)
                    foreach (string list in new[] { "GiftSentDays", "Gifts" })
                        if (chat.Contains(list) && chat[list].IsBsonArray)
                            chat[list] = new BsonArray();
                if (doc.GetValue("dorm", BsonNull.Value) is BsonDocument dorm && dorm.Contains("visits") && dorm["visits"].IsBsonArray)
                    dorm["visits"] = new BsonArray();
                doc.Remove("mentor");
            }
            return doc;
        }

        private static void ReplaceSelf(BsonValue node, long oldUid, long uid)
        {
            if (node is BsonDocument doc)
            {
                foreach (BsonElement element in doc.Elements.ToList())
                {
                    if (SelfKeys.Contains(element.Name) && element.Value.IsNumeric && element.Value.ToInt64() == oldUid)
                        doc[element.Name] = SameType(element.Value, uid);
                    else if (element.Value.IsBsonDocument || element.Value.IsBsonArray)
                        ReplaceSelf(element.Value, oldUid, uid);
                }
            }
            else if (node is BsonArray array)
                foreach (BsonValue item in array)
                    ReplaceSelf(item, oldUid, uid);
        }

        private static BsonValue SameType(BsonValue old, long value) =>
            old.IsInt32 && value is >= int.MinValue and <= int.MaxValue ? new BsonInt32((int)value)
            : old.IsDouble ? new BsonDouble(value)
            : new BsonInt64(value);
    }
}
