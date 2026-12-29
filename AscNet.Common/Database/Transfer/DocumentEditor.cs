using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Driver;

namespace AscNet.Common.Database.Transfer
{
    public sealed class EditRejected : Exception
    {
        public string Code { get; }

        public EditRejected(string code, string message) : base(message) => Code = code;
    }

    /// <summary>
    /// Reads and writes single documents for the database tool. Documents travel as relaxed Extended JSON, which shows
    /// every number as a plain number; a save puts each number back in the type the field had, so editing 5 to 6 in an
    /// Int64 field stays Int64 and the server's models read it as before. Every write is journaled, so it can be undone.
    /// </summary>
    public static class DocumentEditor
    {
        public const string HistoryCollection = "dbtool_history";
        public const int HistoryLimit = 500;

        public static readonly JsonWriterSettings Relaxed = new() { OutputMode = JsonOutputMode.RelaxedExtendedJson, Indent = false };
        public static readonly JsonWriterSettings RelaxedIndented = new() { OutputMode = JsonOutputMode.RelaxedExtendedJson, Indent = true };

        public static string ToJson(BsonValue value, bool indent = false)
        {
            if (value is BsonDocument document)
                return document.ToJson(indent ? RelaxedIndented : Relaxed);
            // A bare value needs a wrapper to be written as Extended JSON.
            string wrapped = new BsonDocument("v", value).ToJson(Relaxed);
            return wrapped[(wrapped.IndexOf(':') + 1)..^1].Trim();
        }

        public static BsonValue ParseValue(string json)
        {
            try
            {
                return BsonDocument.Parse("{\"v\":" + json + "}")["v"];
            }
            catch (Exception ex) when (ex is FormatException or BsonException or ArgumentException)
            {
                throw new EditRejected("bad-json", "The value is not valid JSON: " + ex.Message);
            }
        }

        public static BsonDocument ParseDocument(string json)
        {
            try
            {
                return BsonDocument.Parse(json);
            }
            catch (Exception ex) when (ex is FormatException or BsonException or ArgumentException)
            {
                throw new EditRejected("bad-json", "The document is not valid JSON: " + ex.Message);
            }
        }

        public static void CheckCollection(string name)
        {
            if (!DatabaseArchive.IsTransferable(name))
                throw new EditRejected("bad-collection", $"'{name}' cannot be edited.");
        }

        /// <summary>
        /// Gives each value of <paramref name="edited"/> the BSON type the same field had in <paramref name="original"/>
        /// when the edit only changed its number. Array items follow the item at the same index, or the first item.
        /// </summary>
        public static BsonValue PreserveTypes(BsonValue? original, BsonValue edited)
        {
            if (original is null)
                return edited;
            if (edited is BsonDocument editedDocument && original is BsonDocument originalDocument)
            {
                BsonDocument result = new();
                foreach (BsonElement element in editedDocument)
                    result.Add(element.Name, PreserveTypes(originalDocument.GetValue(element.Name, null), element.Value));
                return result;
            }
            if (edited is BsonArray editedArray && original is BsonArray originalArray)
            {
                BsonArray result = new();
                for (int i = 0; i < editedArray.Count; i++)
                {
                    BsonValue? template = i < originalArray.Count ? originalArray[i] : originalArray.Count > 0 ? originalArray[0] : null;
                    result.Add(PreserveTypes(template, editedArray[i]));
                }
                return result;
            }
            if (!edited.IsNumeric || !original.IsNumeric || edited.BsonType == original.BsonType)
                return edited;
            switch (original.BsonType)
            {
                case BsonType.Int64 when edited.IsInt32 || IsIntegral(edited, long.MinValue, long.MaxValue):
                    return new BsonInt64(edited.ToInt64());
                case BsonType.Int32 when IsIntegral(edited, int.MinValue, int.MaxValue):
                    return new BsonInt32((int)edited.ToInt64());
                case BsonType.Double:
                    return new BsonDouble(edited.ToDouble());
                case BsonType.Decimal128:
                    return new BsonDecimal128(edited.ToDecimal128());
                default:
                    return edited;
            }
        }

        private static bool IsIntegral(BsonValue value, long min, long max)
        {
            if (value.IsInt32 || value.IsInt64)
            {
                long n = value.ToInt64();
                return n >= min && n <= max;
            }
            double d = value.ToDouble();
            return Math.Floor(d) == d && d >= min && d <= max;
        }

        public static BsonDocument? Get(IMongoDatabase db, string collection, BsonValue id)
        {
            CheckCollection(collection);
            return db.GetCollection<BsonDocument>(collection).Find(new BsonDocument("_id", id)).FirstOrDefault();
        }

        /// <summary>
        /// Replaces the document whose id is <paramref name="id"/> with <paramref name="edited"/>, or inserts it when
        /// <paramref name="id"/> is null. Returns the stored document.
        /// </summary>
        public static BsonDocument Save(IMongoDatabase db, string collection, BsonValue? id, BsonDocument edited)
        {
            CheckCollection(collection);
            IMongoCollection<BsonDocument> target = db.GetCollection<BsonDocument>(collection);
            if (id is null)
            {
                BsonDocument fresh = edited.DeepClone().AsBsonDocument;
                if (!fresh.Contains("_id"))
                    fresh.InsertAt(0, new BsonElement("_id", ObjectId.GenerateNewId()));
                if (target.Find(new BsonDocument("_id", fresh["_id"])).Any())
                    throw new EditRejected("duplicate-id", "A document with this _id already exists.");
                target.InsertOne(fresh);
                Journal(db, "insert", collection, fresh["_id"], null, fresh);
                return fresh;
            }
            BsonDocument before = target.Find(new BsonDocument("_id", id)).FirstOrDefault()
                ?? throw new EditRejected("not-found", "The document no longer exists.");
            BsonDocument after = PreserveTypes(before, edited).AsBsonDocument;
            if (!after.Contains("_id"))
                after.InsertAt(0, new BsonElement("_id", before["_id"]));
            else if (!after["_id"].Equals(before["_id"]))
                throw new EditRejected("id-changed", "_id cannot be changed; add a new document instead.");
            ReplaceOneResult result = target.ReplaceOne(new BsonDocument("_id", before["_id"]), after);
            if (result.MatchedCount != 1)
                throw new EditRejected("not-found", "The document no longer exists.");
            Journal(db, "update", collection, before["_id"], before, after);
            return after;
        }

        public static void Delete(IMongoDatabase db, string collection, BsonValue id)
        {
            CheckCollection(collection);
            IMongoCollection<BsonDocument> target = db.GetCollection<BsonDocument>(collection);
            BsonDocument before = target.FindOneAndDelete(new BsonDocument("_id", id))
                ?? throw new EditRejected("not-found", "The document no longer exists.");
            Journal(db, "delete", collection, before["_id"], before, null);
        }

        /// <summary>
        /// The newest history entries, without the document pictures they keep for undo (each can be a whole player's
        /// characters, so reading them would move megabytes for a list that shows a line per entry).
        /// </summary>
        public static List<BsonDocument> History(IMongoDatabase db, int limit = 100)
        {
            return db.GetCollection<BsonDocument>(HistoryCollection).Find(FilterDefinition<BsonDocument>.Empty)
                .Sort(new BsonDocument("_id", -1)).Limit(Math.Clamp(limit, 1, HistoryLimit))
                .Project(Builders<BsonDocument>.Projection.Exclude("before").Exclude("after")).ToList();
        }

        /// <summary>The change group the current write records under; set by <see cref="BeginGroup"/>.</summary>
        private static readonly AsyncLocal<ObjectId?> CurrentGroup = new();

        /// <summary>
        /// Starts one change group: everything <see cref="Record"/> journals until the result is disposed belongs to it, and
        /// undoing any of its entries undoes all of them, so documents one action changed together never disagree.
        /// </summary>
        public static IDisposable BeginGroup()
        {
            ObjectId? previous = CurrentGroup.Value;
            CurrentGroup.Value = ObjectId.GenerateNewId();
            return new GroupScope(previous);
        }

        /// <summary>The change group the running write records under, if any.</summary>
        public static ObjectId? CurrentGroupId => CurrentGroup.Value;

        /// <summary>One history entry of <paramref name="group"/>, or null when the group journaled nothing.</summary>
        public static ObjectId? EntryOfGroup(IMongoDatabase db, ObjectId group) =>
            db.GetCollection<BsonDocument>(HistoryCollection).Find(new BsonDocument("group", group))
                .Project(Builders<BsonDocument>.Projection.Include("_id")).FirstOrDefault()?["_id"].AsObjectId;

        private sealed class GroupScope(ObjectId? previous) : IDisposable
        {
            public void Dispose() => CurrentGroup.Value = previous;
        }

        /// <summary>
        /// After an import or restore the history describes another database: its entries stay listed but can no longer be
        /// undone (an old "delete" would otherwise bring a document back into the new data).
        /// </summary>
        public static void MarkHistoryForeign(IMongoDatabase db) =>
            db.GetCollection<BsonDocument>(HistoryCollection).UpdateMany(FilterDefinition<BsonDocument>.Empty,
                new BsonDocument("$set", new BsonDocument("foreign", true)));

        /// <summary>Optional hook checked for every document transition before <see cref="Undo"/> writes anything.</summary>
        public static Action<string, BsonDocument?, BsonDocument?>? ValidateUndoTransition { get; set; }

        /// <summary>
        /// Puts the documents back as they were before the journaled change, together with every other document the same
        /// action changed; the undo is journaled too (as one group).
        /// </summary>
        public static void Undo(IMongoDatabase db, ObjectId entryId)
        {
            IMongoCollection<BsonDocument> history = db.GetCollection<BsonDocument>(HistoryCollection);
            BsonDocument entry = history.Find(new BsonDocument("_id", entryId)).FirstOrDefault()
                ?? throw new EditRejected("not-found", "That change is no longer in the history.");
            List<BsonDocument> entries = entry.GetValue("group", BsonNull.Value) is { IsObjectId: true } group
                ? history.Find(new BsonDocument("group", group)).Sort(new BsonDocument("_id", 1)).ToList()
                : new List<BsonDocument> { entry };
            if (entries.Any(e => e.GetValue("action", "").ToString() == "delete-account"))
                throw new EditRejected("use-backup", "An account deletion is undone by restoring the backup taken before it.");
            if (entries.Any(e => e.GetValue("foreign", false).ToBoolean()))
                throw new EditRejected("before-import", "This change was made before the data was imported or restored; it cannot be undone now.");
            if (entries.Any(e => e.GetValue("undone", false).ToBoolean()))
                throw new EditRejected("already-undone", "This change was already undone.");
            // The history keeps its newest entries; an action whose oldest entries were dropped (a long one, or one that
            // aged out) cannot be put back whole, and putting back part of it would leave its documents disagreeing.
            if (entries.Any(e => e.GetValue("trimmed", false).ToBoolean()))
                throw new EditRejected("group-changed", "Part of this change is no longer in the history.");

            // Walk the group backwards over a picture of each document, so a document changed twice in one action is
            // checked against its last state and put back to its first.
            Dictionary<(string Collection, BsonValue Id), BsonDocument?> state = new();
            Dictionary<(string Collection, BsonValue Id), BsonDocument?> original = new();
            BsonDocument? Current(string collection, BsonValue id)
            {
                if (!state.TryGetValue((collection, id), out BsonDocument? doc))
                {
                    CheckCollection(collection);
                    doc = db.GetCollection<BsonDocument>(collection).Find(new BsonDocument("_id", id)).FirstOrDefault();
                    state[(collection, id)] = doc;
                    original[(collection, id)] = doc;
                }
                return doc;
            }
            List<(string Collection, BsonValue Id, BsonDocument? From, BsonDocument? To, string? Note)> steps = new();
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                BsonDocument e = entries[i];
                string collection = e["collection"].AsString;
                BsonValue id = e["doc_id"];
                BsonDocument? current = Current(collection, id);
                BsonDocument? expected = e["after"].IsBsonDocument ? e["after"].AsBsonDocument : null;
                if (!Equals(current, expected))
                    throw new EditRejected("changed-since", "The document changed after that edit; undo the later change first.");
                BsonDocument? before = e["before"].IsBsonDocument ? e["before"].AsBsonDocument : null;
                ValidateUndoTransition?.Invoke(collection, current, before);
                state[(collection, id)] = before;
                steps.Add((collection, id, current, before, e.GetValue("note", BsonNull.Value) is { IsString: true } note ? note.AsString : null));
            }
            // Removals first, so a document put back never collides with one the same action added in its place (a unique
            // index); and all or nothing: when one write fails, the ones already made are reverted.
            List<((string Collection, BsonValue Id) Key, BsonDocument? Final)> writes = state.Where(pair => pair.Value is null)
                .Concat(state.Where(pair => pair.Value is not null)).Select(pair => (pair.Key, pair.Value)).ToList();
            List<(string Collection, BsonValue Id)> applied = new();
            void Put(string collection, BsonValue id, BsonDocument? doc)
            {
                IMongoCollection<BsonDocument> target = db.GetCollection<BsonDocument>(collection);
                if (doc is null)
                    target.DeleteOne(new BsonDocument("_id", id));
                else
                    target.ReplaceOne(new BsonDocument("_id", id), doc, new ReplaceOptions { IsUpsert = true });
            }
            try
            {
                foreach (((string collection, BsonValue id), BsonDocument? final) in writes)
                {
                    applied.Add((collection, id));
                    Put(collection, id, final);
                }
            }
            catch (MongoException ex)
            {
                for (int i = applied.Count - 1; i >= 0; i--)
                    Put(applied[i].Collection, applied[i].Id, original[applied[i]]);
                throw new EditRejected("changed-since", "The change could not be undone; other data now conflicts with it: " + ex.Message);
            }
            history.UpdateMany(new BsonDocument("_id", new BsonDocument("$in", new BsonArray(entries.Select(e => e["_id"])))),
                new BsonDocument("$set", new BsonDocument("undone", true)));
            using IDisposable? scope = CurrentGroup.Value is null ? BeginGroup() : null;
            foreach ((string collection, BsonValue id, BsonDocument? from, BsonDocument? to, string? note) in steps)
                Record(db, "undo", collection, id, from, to, note);
        }

        private static void Journal(IMongoDatabase db, string action, string collection, BsonValue id, BsonDocument? before, BsonDocument? after) =>
            Record(db, action, collection, id, before, after, null);

        /// <summary>
        /// Journals one change made elsewhere (the player page writes through the server's own helpers), so the history
        /// lists it and <see cref="Undo"/> can put the document back. <paramref name="note"/> says what changed.
        /// </summary>
        public static void Record(IMongoDatabase db, string action, string collection, BsonValue id, BsonDocument? before, BsonDocument? after, string? note)
        {
            IMongoCollection<BsonDocument> history = db.GetCollection<BsonDocument>(HistoryCollection);
            BsonDocument entry = new()
            {
                { "_id", ObjectId.GenerateNewId() },
                { "at", DateTime.UtcNow },
                { "action", action },
                { "collection", collection },
                { "doc_id", id },
                { "before", (BsonValue?)before ?? BsonNull.Value },
                { "after", (BsonValue?)after ?? BsonNull.Value },
            };
            if (CurrentGroup.Value is ObjectId group)
                entry["group"] = group;
            if (!string.IsNullOrEmpty(note))
            {
                entry["note"] = note;
                // The kind and values let the page say the note in the player's language (ToolText).
                if (ToolText.Note(note) is { } info)
                {
                    entry["note_kind"] = info.Kind;
                    entry["note_args"] = new BsonDocument(info.Args.Select(pair => new BsonElement(pair.Key, pair.Value)));
                }
            }
            history.InsertOne(entry);
            BsonDocument? oldest = history.Find(FilterDefinition<BsonDocument>.Empty).Sort(new BsonDocument("_id", -1))
                .Skip(HistoryLimit).Limit(1).Project(Builders<BsonDocument>.Projection.Include("_id")).FirstOrDefault();
            if (oldest is not null)
            {
                BsonDocument dropped = new("_id", new BsonDocument("$lte", oldest["_id"]));
                List<BsonValue> groups = history.Distinct<BsonValue>("group", dropped).ToList().Where(g => g.IsObjectId).ToList();
                history.DeleteMany(dropped);
                // What is left of those actions can no longer be undone as a whole (see Undo).
                if (groups.Count > 0)
                    history.UpdateMany(new BsonDocument("group", new BsonDocument("$in", new BsonArray(groups))),
                        new BsonDocument("$set", new BsonDocument("trimmed", true)));
            }
        }
    }
}
