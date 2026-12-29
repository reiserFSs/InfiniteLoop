using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AscNet.Common.Database;
using AscNet.Common.Database.Models;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.GameServer.Handlers;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Options;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>One shape in the schema: what a stored value is and, for containers, what they hold.</summary>
    public sealed class SchemaNode
    {
        /// <summary>
        /// <c>int32</c>, <c>int64</c>, <c>double</c>, <c>decimal</c>, <c>bool</c>, <c>string</c>, <c>date</c>, <c>objectid</c>,
        /// <c>binary</c>, <c>enum</c>, <c>object</c> (see <see cref="Type"/>), <c>array</c> (see <see cref="Item"/>),
        /// <c>map</c> (see <see cref="Key"/>, <see cref="Value"/>, <see cref="Rep"/>) or <c>any</c> (not described).
        /// </summary>
        public string Kind { get; init; } = "any";
        public string? Type { get; init; }
        public SchemaNode? Item { get; init; }
        public SchemaNode? Key { get; init; }
        public SchemaNode? Value { get; init; }
        /// <summary>Maps only: <c>document</c> ({key: value}), <c>arrayOfDocuments</c> ([{k, v}]) or <c>arrayOfArrays</c> ([[k, v]]).</summary>
        public string? Rep { get; init; }
        /// <summary>Enums only: how the value is stored (<c>int32</c>, <c>int64</c> or <c>string</c>) and the names it can take.</summary>
        public string? Stored { get; init; }
        public IReadOnlyList<EnumValue>? Values { get; init; }
        public bool Nullable { get; init; }
        /// <summary>The game table the number refers to: <c>item</c>, <c>character</c>, <c>equip</c>, <c>fashion</c> or <c>stage</c>.</summary>
        public string? Label { get; set; }
    }

    public sealed record EnumValue(string Name, long Value);

    /// <summary>One stored field of a class. <c>Default</c> is the value a new object has, as canonical Extended JSON.</summary>
    public sealed class SchemaField
    {
        public string Name { get; init; } = "";
        public string Member { get; init; } = "";
        public SchemaNode Node { get; init; } = new();
        public string? Default { get; init; }
        public bool Id { get; init; }
        public bool Secret { get; init; }
    }

    public sealed class SchemaType
    {
        public string Name { get; init; } = "";
        public List<SchemaField> Fields { get; } = new();
    }

    public sealed class SchemaView
    {
        public string Collection { get; init; } = "";
        public string Root { get; init; } = "";
        public Dictionary<string, SchemaType> Types { get; } = new();
    }

    /// <summary>One of a player's documents, as the "all data" list shows it.</summary>
    public sealed record TreeDocument(string Collection, string Id, string Summary, int Bytes);

    /// <summary>
    /// "All data" on the player page: every document the server keeps for a player, editable field by field. The shape
    /// of each document comes from the server's own C# models through the driver's class maps, so fields the sparse
    /// convention leaves out until they are set still show, with their stored type; a change is turned into that type
    /// and must still load into the model before it is written, so the server can always read what the tool saved.
    /// Every save is journaled, so the history tab can undo it. Callers run writes only while nobody is playing.
    /// </summary>
    public static class DataTree
    {
        public const int MaxOps = 500;
        private const int MaxTypes = 4000;
        private const int MaxDefaultLength = 4096;

        /// <summary>Account fields that are never shown or changed here: a password reset is not this tool's job.</summary>
        private static readonly HashSet<string> SecretAccountFields = new(StringComparer.Ordinal) { "password", "token" };

        public static readonly JsonWriterSettings Canonical = new() { OutputMode = JsonOutputMode.CanonicalExtendedJson, Indent = false };

        private sealed record PlayerCollection(string Name, Func<Type> Model, Func<long, FilterDefinition<BsonDocument>> Filter);

        private static readonly FilterDefinitionBuilder<BsonDocument> F = Builders<BsonDocument>.Filter;

        /// <summary>
        /// Everything stored per player, in the order the page lists it. Team records (DLC Relink rankings) and guilds are
        /// shared, and vote records are server-wide, so they are not a player's own documents.
        /// </summary>
        private static readonly PlayerCollection[] PlayerCollections =
        {
            new("players", () => typeof(Player), uid => F.Or(F.Eq("player_data._id", uid), F.Eq("player_data.Id", uid))),
            new("inventory", () => typeof(Inventory), uid => F.Eq("uid", uid)),
            new("characters", () => typeof(Character), uid => F.Eq("uid", uid)),
            new("stages", () => typeof(Stage), uid => F.Eq("uid", uid)),
            new("commander_data", () => typeof(CommanderData), uid => F.Eq("_id", uid)),
            new("big_world_mainline_data", () => typeof(BigWorldMainlineData), uid => F.Eq("_id", uid)),
            new("race_data", () => typeof(RaceData), uid => F.Eq("_id", uid)),
            new("boss_activity_stories", BossActivityStoryType, uid => F.Eq("uid", uid)),
            new("boss_inshot_rank_entries", () => typeof(BossInshotRankEntry), uid => F.Eq("player_id", uid)),
            new("transfinite_tower_rank_entries", () => typeof(TransfiniteTowerRankEntry), uid => F.Eq("player_id", uid)),
            new("same_color_game_rank_entries", () => typeof(SameColorGameRankEntry), uid => F.Eq("player_id", uid)),
            new("accounts", () => typeof(Account), uid => F.Eq("uid", uid)),
        };

        public static IReadOnlyList<string> Collections { get; } = PlayerCollections.Select(c => c.Name).ToArray();

        /// <summary>Each of the player's collections with its server model and the filter that finds the player's documents.</summary>
        public static IReadOnlyList<(string Name, Type Model, FilterDefinition<BsonDocument> Filter)> Owned(long uid) =>
            PlayerCollections.Select(c => (c.Name, c.Model(), c.Filter(uid))).ToList();

        private static IMongoDatabase Db => Common.Common.db;

        // The story record class is private to the boss module; the tool still describes and checks it.
        private static Type BossActivityStoryType() =>
            typeof(StageClears).Assembly.GetType("AscNet.GameServer.Handlers.BossModule+BossActivityStoryRecord", throwOnError: false)
            ?? throw new InvalidOperationException("BossModule.BossActivityStoryRecord was not found.");

        private static PlayerCollection Find(string collection) =>
            PlayerCollections.FirstOrDefault(c => c.Name == collection)
            ?? throw new EditRejected("bad-collection", $"'{collection}' is not one of a player's collections.");

        public static Type ModelOf(string collection) => Find(collection).Model();

        /// <summary>
        /// The server model a document of <paramref name="collection"/> must load into, for the player's collections and the
        /// shared ones the server reads with a model; null for collections it only reads as raw documents.
        /// </summary>
        public static Type? KnownModel(string collection)
        {
            if (PlayerCollections.FirstOrDefault(c => c.Name == collection) is { } own)
                return own.Model();
            return collection switch
            {
                "guilds" => typeof(Guild),
                "vote_records" => typeof(VoteRecord),
                "dlc_relink_final_ranking_entries" => typeof(DlcRelinkFinalRankingEntry),
                _ => null,
            };
        }

        /// <summary>True for an account's password and sign-in token, which this tool never shows or changes.</summary>
        public static bool IsSecretField(string collection, string field) =>
            (collection == "accounts" && SecretAccountFields.Contains(field)) || (collection == "players" && field == "token");

        // ---- reading ----

        public static IReadOnlyList<TreeDocument> Documents(long uid)
        {
            if (!Db.GetCollection<BsonDocument>("accounts").Find(F.Eq("uid", uid)).Any()
                && !Db.GetCollection<BsonDocument>("players").Find(Find("players").Filter(uid)).Any())
                throw new EditRejected("no-player", $"There is no player {uid}.");
            List<TreeDocument> documents = new();
            foreach (PlayerCollection collection in PlayerCollections)
                foreach (BsonDocument doc in Db.GetCollection<BsonDocument>(collection.Name).Find(collection.Filter(uid))
                             .Sort(new BsonDocument("_id", 1)).Limit(200).ToList())
                    documents.Add(new TreeDocument(collection.Name, ToCanonical(doc["_id"]), Summary(collection.Name, doc), doc.ToBson().Length));
            return documents;
        }

        /// <summary>The ids of the documents <see cref="Documents"/> lists, read without the documents themselves.</summary>
        public static IReadOnlyList<(string Collection, BsonValue Id)> DocumentIds(long uid)
        {
            List<(string, BsonValue)> ids = new();
            foreach (PlayerCollection collection in PlayerCollections)
                foreach (BsonDocument doc in Db.GetCollection<BsonDocument>(collection.Name).Find(collection.Filter(uid))
                             .Sort(new BsonDocument("_id", 1)).Limit(200).Project(Builders<BsonDocument>.Projection.Include("_id")).ToList())
                    ids.Add((collection.Name, doc["_id"]));
            return ids;
        }

        private static string Summary(string collection, BsonDocument doc)
        {
            List<string> parts = new();
            foreach (string key in new[] { "activity_id", "boss_id", "chapter_id", "section_id", "username", "score" })
                if (doc.TryGetValue(key, out BsonValue value) && !value.IsBsonDocument && !value.IsBsonArray)
                    parts.Add($"{key} {DocumentEditor.ToJson(value)}");
            if (parts.Count == 0)
                parts.Add(string.Join(", ", doc.Names.Where(n => n != "_id").Take(5)));
            string text = string.Join(" · ", parts);
            return text.Length > 120 ? text[..120] + "…" : text;
        }

        /// <summary>One document with its secrets taken out, as canonical Extended JSON, and the version a save must match.</summary>
        public static (string Json, string Version, IReadOnlyList<string> Hidden) Read(string collection, BsonValue id)
        {
            BsonDocument doc = Load(collection, id);
            (BsonDocument shown, List<string> hidden) = Redact(collection, doc);
            return (shown.ToJson(Canonical), Version(doc), hidden);
        }

        private static BsonDocument Load(string collection, BsonValue id)
        {
            Find(collection);
            return Db.GetCollection<BsonDocument>(collection).Find(F.Eq("_id", id)).FirstOrDefault()
                ?? throw new EditRejected("not-found", "The document no longer exists.");
        }

        public static (BsonDocument Shown, List<string> Hidden) Redact(string collection, BsonDocument doc)
        {
            List<string> hidden = new();
            if (collection != "accounts" && collection != "players")
                return (doc, hidden);
            BsonDocument shown = doc.DeepClone().AsBsonDocument;
            IEnumerable<string> secretFields = collection == "accounts" ? SecretAccountFields : ["token"];
            foreach (string name in secretFields)
                if (shown.Contains(name))
                {
                    shown.Remove(name);
                    hidden.Add(name);
                }
            return (shown, hidden);
        }

        public static string Version(BsonDocument doc) => Convert.ToHexString(SHA1.HashData(doc.ToBson())).ToLowerInvariant();

        public static string ToCanonical(BsonValue value)
        {
            string wrapped = new BsonDocument("v", value).ToJson(Canonical);
            return wrapped[(wrapped.IndexOf(':') + 1)..^1].Trim();
        }

        // ---- names next to numbers ----

        private static readonly ConcurrentDictionary<string, Dictionary<long, string>> NameTables = new();

        public static Dictionary<long, string> Names(string kind, IEnumerable<long> ids)
        {
            Dictionary<long, string> result = new();
            if (kind == "stage")
            {
                foreach (long id in ids.Distinct().Take(500))
                    if (StageClears.Find(id) is { } row && !string.IsNullOrWhiteSpace(row.Name))
                        result[id] = row.Name.Trim();
                return result;
            }
            Dictionary<long, string> table = NameTables.GetOrAdd(kind, k =>
                PlayerEditor.Catalog(k).GroupBy(e => (long)e.Id).ToDictionary(g => g.Key, g => g.First().Detail is { Length: > 0 } detail
                    ? g.First().Name + " · " + detail : g.First().Name));
            foreach (long id in ids.Distinct().Take(500))
                if (table.TryGetValue(id, out string? name))
                    result[id] = name;
            return result;
        }

        // ---- the schema ----

        private static readonly ConcurrentDictionary<string, SchemaView> Schemas = new();

        public static SchemaView Schema(string collection) => Schemas.GetOrAdd(collection, name => new SchemaBuilder(name, ModelOf(name)).Build());

        private sealed class SchemaBuilder
        {
            private readonly string collection;
            private readonly Type root;
            private readonly SchemaView view;
            private readonly Queue<Type> pending = new();

            public SchemaBuilder(string collection, Type root)
            {
                this.collection = collection;
                this.root = root;
                view = new SchemaView { Collection = collection, Root = Key(root) };
            }

            public SchemaView Build()
            {
                Enqueue(root);
                while (pending.Count > 0)
                    Describe(pending.Dequeue());
                return view;
            }

            private static string Key(Type type) => type.FullName ?? type.Name;

            private void Enqueue(Type type)
            {
                string key = Key(type);
                if (view.Types.ContainsKey(key) || view.Types.Count >= MaxTypes)
                    return;
                view.Types[key] = new SchemaType { Name = Readable(type) };
                pending.Enqueue(type);
            }

            private static string Readable(Type type) => type.IsNested && type.DeclaringType is { } outer ? outer.Name + "." + type.Name : type.Name;

            private void Describe(Type type)
            {
                SchemaType described = view.Types[Key(type)];
                BsonClassMap map;
                try
                {
                    map = BsonClassMap.LookupClassMap(type);
                }
                catch (Exception)
                {
                    return;
                }
                object? prototype = Prototype(type);
                foreach (BsonMemberMap member in map.AllMemberMaps)
                {
                    IBsonSerializer serializer;
                    try
                    {
                        serializer = member.GetSerializer();
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    SchemaNode node = Node(serializer, member.MemberType);
                    node.Label ??= LabelFor(type, member.MemberName, node);
                    if (node.Kind == "array" && node.Item is { } item && IsNumber(item))
                        item.Label ??= LabelFromName(ListElementName(member.MemberName));
                    bool secret = IsSecretField(collection, member.ElementName) && type == root;
                    described.Fields.Add(new SchemaField
                    {
                        Name = member.ElementName,
                        Member = member.MemberName,
                        Node = node,
                        Default = secret ? null : Default(prototype, member, serializer),
                        Id = member == map.IdMemberMap,
                        Secret = secret,
                    });
                }
            }

            private static object? Prototype(Type type)
            {
                if (type.IsAbstract || type.IsInterface || type.ContainsGenericParameters)
                    return null;
                try
                {
                    return Activator.CreateInstance(type, nonPublic: true);
                }
                catch (Exception)
                {
                    return null;
                }
            }

            private static string? Default(object? prototype, BsonMemberMap member, IBsonSerializer serializer)
            {
                if (prototype is null)
                    return null;
                try
                {
                    object? value = member.Getter(prototype);
                    if (value is null)
                        return "null";
                    string json = ToCanonical(SerializeValue(serializer, member.MemberType, value));
                    return json.Length <= MaxDefaultLength ? json : null;
                }
                catch (Exception)
                {
                    return null;
                }
            }

            private SchemaNode Node(IBsonSerializer serializer, Type nominal)
            {
                bool nullable = false;
                Type? underlying = System.Nullable.GetUnderlyingType(nominal);
                if (underlying is not null && serializer is IChildSerializerConfigurable child)
                {
                    serializer = child.ChildSerializer;
                    nominal = underlying;
                    nullable = true;
                }
                if (nominal == typeof(byte[]))
                    return new SchemaNode { Kind = "binary", Nullable = true };
                if (serializer is IBsonDictionarySerializer dictionary)
                {
                    (Type keyType, Type valueType) = DictionaryTypes(nominal);
                    return new SchemaNode
                    {
                        Kind = "map",
                        Rep = dictionary.DictionaryRepresentation switch
                        {
                            DictionaryRepresentation.ArrayOfDocuments => "arrayOfDocuments",
                            DictionaryRepresentation.ArrayOfArrays => "arrayOfArrays",
                            _ => "document",
                        },
                        Key = Node(dictionary.KeySerializer, keyType),
                        Value = Node(dictionary.ValueSerializer, valueType),
                        Nullable = true,
                    };
                }
                if (nominal != typeof(string) && serializer is IBsonArraySerializer array && array.TryGetItemSerializationInfo(out BsonSerializationInfo info))
                    return new SchemaNode { Kind = "array", Item = Node(info.Serializer, info.NominalType), Nullable = true };
                if (nominal.IsEnum)
                {
                    string stored = Sample(serializer, nominal) switch { BsonType.String => "string", BsonType.Int64 => "int64", _ => "int32" };
                    return new SchemaNode
                    {
                        Kind = "enum",
                        Stored = stored,
                        Nullable = nullable,
                        Values = Enum.GetValues(nominal).Cast<object>()
                            .Select(v => new EnumValue(Enum.GetName(nominal, v) ?? v.ToString()!, Convert.ToInt64(v, CultureInfo.InvariantCulture)))
                            .DistinctBy(v => v.Name).ToList(),
                    };
                }
                if (IsClass(nominal) && serializer is IBsonDocumentSerializer)
                {
                    Enqueue(nominal);
                    return new SchemaNode { Kind = "object", Type = Key(nominal), Nullable = true };
                }
                BsonType? sampled = Sample(serializer, nominal);
                string kind = sampled switch
                {
                    BsonType.Int32 => "int32",
                    BsonType.Int64 => "int64",
                    BsonType.Double => "double",
                    BsonType.Decimal128 => "decimal",
                    BsonType.Boolean => "bool",
                    BsonType.String => "string",
                    BsonType.DateTime => "date",
                    BsonType.ObjectId => "objectid",
                    BsonType.Binary => "binary",
                    _ => "any",
                };
                return new SchemaNode { Kind = kind, Nullable = nullable || !nominal.IsValueType };
            }

            private static bool IsClass(Type type) =>
                type.IsClass && type != typeof(string) && type != typeof(object) && !typeof(BsonValue).IsAssignableFrom(type)
                && !typeof(IEnumerable).IsAssignableFrom(type) && !type.ContainsGenericParameters;

            private static (Type Key, Type Value) DictionaryTypes(Type type)
            {
                foreach (Type candidate in new[] { type }.Concat(type.GetInterfaces()))
                    if (candidate.IsGenericType && candidate.GetGenericTypeDefinition() is { } definition
                        && (definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>) || definition == typeof(Dictionary<,>)))
                        return (candidate.GetGenericArguments()[0], candidate.GetGenericArguments()[1]);
                return (typeof(string), typeof(object));
            }

            private static BsonType? Sample(IBsonSerializer serializer, Type nominal)
            {
                object? sample = nominal == typeof(string) ? "" : nominal.IsValueType ? Activator.CreateInstance(nominal) : null;
                if (sample is null)
                    return null;
                try
                {
                    return SerializeValue(serializer, nominal, sample).BsonType;
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }

        private static BsonValue SerializeValue(IBsonSerializer serializer, Type nominal, object? value)
        {
            BsonDocument holder = new();
            using (BsonDocumentWriter writer = new(holder))
            {
                writer.WriteStartDocument();
                writer.WriteName("v");
                serializer.Serialize(BsonSerializationContext.CreateRoot(writer), new BsonSerializationArgs(nominal, false, false), value);
                writer.WriteEndDocument();
            }
            return holder["v"];
        }

        private static bool IsNumber(SchemaNode node) => node.Kind is "int32" or "int64";

        private static string ListElementName(string member)
        {
            string name = member;
            if (name.EndsWith("List", StringComparison.Ordinal))
                name = name[..^4];
            if (name.EndsWith("Ids", StringComparison.Ordinal))
                name = name[..^1];
            return name;
        }

        /// <summary>Which game table a number names, from the class and the field. Only the plain cases are labelled.</summary>
        private static string? LabelFor(Type owner, string member, SchemaNode node)
        {
            if (!IsNumber(node))
                return null;
            if (owner == typeof(Item) && member == nameof(Item.Id))
                return "item";
            if (owner == typeof(CharacterData) && member == nameof(CharacterData.Id))
                return "character";
            if (owner == typeof(EquipData) && member == nameof(EquipData.TemplateId))
                return "equip";
            if (owner == typeof(FashionList) && member == nameof(FashionList.Id))
                return "fashion";
            return LabelFromName(member);
        }

        private static string? LabelFromName(string member)
        {
            string name = member.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
            if (name.EndsWith("itemid", StringComparison.Ordinal))
                return "item";
            if (name.EndsWith("characterid", StringComparison.Ordinal) || name.EndsWith("charid", StringComparison.Ordinal))
                return "character";
            if (name.EndsWith("fashionid", StringComparison.Ordinal) && !name.EndsWith("weaponfashionid", StringComparison.Ordinal))
                return "fashion";
            if (name.EndsWith("stageid", StringComparison.Ordinal))
                return "stage";
            return null;
        }

        // ---- saving ----

        /// <summary>One change: <c>set</c> a value, <c>unset</c> a field or array entry, <c>insert</c> into an array, <c>move</c> an entry.</summary>
        public sealed record TreeOp(string Op, IReadOnlyList<object> Path, string? Value, int? To);

        public static List<TreeOp> ParseOps(JsonArray? ops)
        {
            if (ops is null || ops.Count == 0)
                throw new EditRejected("missing", "There is nothing to save.");
            if (ops.Count > MaxOps)
                throw new EditRejected("too-many", $"Save at most {MaxOps} changes at a time.");
            List<TreeOp> parsed = new();
            foreach (JsonNode? node in ops)
            {
                if (node is not JsonObject op || op["op"]?.GetValue<string>() is not { } name || op["path"] is not JsonArray path)
                    throw new EditRejected("bad-op", "Each change needs 'op' and 'path'.");
                List<object> segments = new();
                foreach (JsonNode? segment in path)
                {
                    if (segment is JsonValue value && value.TryGetValue(out string? text))
                        segments.Add(text);
                    else if (segment is JsonValue number && number.TryGetValue(out int index))
                        segments.Add(index);
                    else
                        throw new EditRejected("bad-path", "A path holds field names and array positions only.");
                }
                string? json = op["value"] is JsonValue v && v.TryGetValue(out string? s) ? s : op["value"] is null ? null
                    : throw new EditRejected("bad-op", "'value' is Extended JSON text.");
                int? to = op["to"] is JsonValue t && t.TryGetValue(out int target) ? target : null;
                parsed.Add(new TreeOp(name, segments, json, to));
            }
            return parsed;
        }

        public sealed record TreeSaved(string Json, string Version, IReadOnlyList<string> Hidden);

        /// <summary>
        /// Applies <paramref name="ops"/> to the document, in order, as the page made them. The document must still be the
        /// one the page loaded (<paramref name="version"/>), every value takes the stored type its field has, and the result
        /// must load into the server's model; otherwise nothing is written.
        /// </summary>
        public static TreeSaved Apply(string collection, BsonValue id, string? version, IReadOnlyList<TreeOp> ops)
        {
            Type model = ModelOf(collection);
            SchemaView schema = Schema(collection);
            BsonDocument before = Load(collection, id);
            // The page must name the version it loaded: without one a page left open across a game session would overwrite it.
            if (version is null)
                throw new EditRejected("missing", "'version' is required: open the document again.");
            // The check and the replace run under the tool's single write lock with the game closed, so nothing can save in between.
            if (version != Version(before))
                throw new EditRejected("changed-since", "The document changed after the page loaded it; open it again.");
            BsonDocument after = before.DeepClone().AsBsonDocument;
            SchemaNode rootNode = new() { Kind = "object", Type = schema.Root };
            foreach (TreeOp op in ops)
                ApplyOne(collection, schema, rootNode, after, op);
            if (after.Equals(before))
                throw new EditRejected("missing", "Nothing changed.");
            CheckOwner(collection, before, after);
            CheckLoads(model, before, after);
            if (collection == "players")
                AscNet.GameServer.Game.OfflineContent.SanitizeRawPlayerWrite(before, after);
            IMongoCollection<BsonDocument> target = Db.GetCollection<BsonDocument>(collection);
            ReplaceOneResult result = target.ReplaceOne(F.Eq("_id", before["_id"]), after);
            if (result.MatchedCount != 1)
                throw new EditRejected("not-found", "The document no longer exists.");
            DocumentEditor.Record(Db, "update", collection, before["_id"], before, after, Note(collection, ops));
            (BsonDocument shown, List<string> hidden) = Redact(collection, after);
            return new TreeSaved(shown.ToJson(Canonical), Version(after), hidden);
        }

        /// <summary>
        /// Where each collection says whose document it is (the <c>_id</c> of the others is already fixed). Changing it would
        /// hand the data to another player, who would then own two, or to nobody, and the game would start the owner afresh.
        /// </summary>
        private static readonly Dictionary<string, string[][]> OwnerPaths = new()
        {
            ["players"] = [["player_data", "_id"], ["player_data", "Id"]],
            ["inventory"] = [["uid"]],
            ["characters"] = [["uid"]],
            ["stages"] = [["uid"]],
            ["boss_activity_stories"] = [["uid"]],
            ["accounts"] = [["uid"]],
            ["boss_inshot_rank_entries"] = [["player_id"]],
            ["transfinite_tower_rank_entries"] = [["player_id"]],
            ["same_color_game_rank_entries"] = [["player_id"]],
        };

        private static BsonValue? At(BsonDocument doc, string[] path)
        {
            BsonValue current = doc;
            foreach (string part in path)
            {
                if (current is not BsonDocument d || !d.TryGetValue(part, out BsonValue next))
                    return null;
                current = next;
            }
            return current;
        }

        private static void CheckOwner(string collection, BsonDocument before, BsonDocument after)
        {
            if (!OwnerPaths.TryGetValue(collection, out string[][]? paths))
                return;
            foreach (string[] path in paths)
            {
                BsonValue? was = At(before, path);
                if (was is not null && !was.Equals(At(after, path)))
                    throw new EditRejected("owner-changed", $"{string.Join(".", path)} says whose document this is, so it cannot change.");
            }
        }

        private static string Note(string collection, IReadOnlyList<TreeOp> ops)
        {
            string text = string.Join("; ", ops.Select(o => o.Op + " " + string.Join(".", o.Path)));
            text = collection + ": " + text;
            return text.Length > 300 ? text[..300] + "…" : text;
        }

        /// <summary>A save may not leave a document the server cannot read; a document that was already unreadable may be fixed.</summary>
        public static void CheckLoads(Type model, BsonDocument? before, BsonDocument after)
        {
            string? problem = LoadProblem(model, after);
            if (problem is not null && (before is null || LoadProblem(model, before) is null))
                throw new EditRejected("not-loadable", "The server could not read the document after this change: " + problem);
        }

        public static string? LoadProblem(Type model, BsonDocument doc)
        {
            try
            {
                BsonSerializer.Deserialize(doc, model);
                return null;
            }
            catch (Exception ex)
            {
                return ex.GetBaseException().Message;
            }
        }

        private static void ApplyOne(string collection, SchemaView schema, SchemaNode rootNode, BsonDocument doc, TreeOp op)
        {
            if (op.Path.Count == 0)
                throw new EditRejected("bad-path", "A change needs a field.");
            if (op.Path[0] is string first && first == "_id")
                throw new EditRejected("id-changed", "_id cannot be changed.");
            if (op.Path[0] is string field && IsSecretField(collection, field))
                throw new EditRejected("secret-field", "Passwords and sign-in tokens are not changed here.");
            BsonValue container = doc;
            SchemaNode? node = rootNode;
            for (int i = 0; i < op.Path.Count - 1; i++)
                (container, node) = Child(schema, container, node, op.Path[i], op.Path);
            object last = op.Path[^1];
            SchemaNode? childNode = ChildNode(schema, container, node, last);
            string where = string.Join(".", op.Path);
            switch (op.Op)
            {
                case "set":
                {
                    BsonValue? original = container switch
                    {
                        BsonDocument d when last is string key => d.GetValue(key, null),
                        BsonArray a when last is int index && index >= 0 && index < a.Count => a[index],
                        _ => null,
                    };
                    BsonValue value = Value(schema, op.Value, childNode, original, where);
                    if (container is BsonDocument d2 && last is string name)
                        d2[name] = value;
                    else if (container is BsonArray a2 && last is int index && index >= 0 && index < a2.Count)
                        a2[index] = value;
                    else
                        throw new EditRejected("bad-path", $"{where} is not there.");
                    break;
                }
                case "unset":
                    if (container is BsonDocument d3 && last is string key3 && d3.Contains(key3))
                        d3.Remove(key3);
                    else if (container is BsonArray a3 && last is int index3 && index3 >= 0 && index3 < a3.Count)
                        a3.RemoveAt(index3);
                    else
                        throw new EditRejected("bad-path", $"{where} is not there.");
                    break;
                case "insert":
                {
                    if (container is not BsonArray a4 || last is not int index4 || index4 < 0 || index4 > a4.Count)
                        throw new EditRejected("bad-path", $"{where} is not a place in a list.");
                    SchemaNode? itemNode = ItemNode(node);
                    a4.Insert(index4, Value(schema, op.Value, itemNode, a4.Count > 0 ? a4[Math.Min(index4, a4.Count - 1)] : null, where));
                    break;
                }
                case "move":
                {
                    if (container is not BsonArray a5 || last is not int from || from < 0 || from >= a5.Count
                        || op.To is not int to || to < 0 || to >= a5.Count)
                        throw new EditRejected("bad-path", $"{where} cannot move there.");
                    BsonValue moved = a5[from];
                    a5.RemoveAt(from);
                    a5.Insert(to, moved);
                    break;
                }
                default:
                    throw new EditRejected("bad-op", $"'{op.Op}' is not a change this page makes.");
            }
        }

        private static (BsonValue Value, SchemaNode? Node) Child(SchemaView schema, BsonValue container, SchemaNode? node, object segment, IReadOnlyList<object> path)
        {
            SchemaNode? next = ChildNode(schema, container, node, segment);
            BsonValue? value = container switch
            {
                BsonDocument d when segment is string key => d.GetValue(key, null),
                BsonArray a when segment is int index && index >= 0 && index < a.Count => a[index],
                _ => null,
            };
            if (value is null || !(value.IsBsonDocument || value.IsBsonArray))
                throw new EditRejected("bad-path", $"{string.Join(".", path)} is not there.");
            return (value, next);
        }

        private static SchemaNode? ChildNode(SchemaView schema, BsonValue container, SchemaNode? node, object segment)
        {
            if (node is null)
                return null;
            switch (node.Kind)
            {
                case "object" when segment is string key && node.Type is not null && schema.Types.TryGetValue(node.Type, out SchemaType? type):
                    return type.Fields.FirstOrDefault(f => f.Name == key)?.Node;
                case "map" when node.Rep == "document" && segment is string:
                    return node.Value;
                case "map" when segment is int:
                    return ItemNode(node);
                case "array" when segment is int:
                    return node.Item;
                case "pair" when segment is string key:
                    return key == "k" ? node.Key : key == "v" ? node.Value : null;
                case "pairArray" when segment is int index:
                    return index == 0 ? node.Key : index == 1 ? node.Value : null;
                default:
                    return null;
            }
        }

        private static SchemaNode? ItemNode(SchemaNode? node) => node switch
        {
            { Kind: "array" } => node.Item,
            { Kind: "map", Rep: "arrayOfDocuments" } => new SchemaNode { Kind = "pair", Key = node.Key, Value = node.Value },
            { Kind: "map", Rep: "arrayOfArrays" } => new SchemaNode { Kind = "pairArray", Key = node.Key, Value = node.Value },
            _ => null,
        };

        private static BsonValue Value(SchemaView schema, string? json, SchemaNode? node, BsonValue? original, string where)
        {
            if (json is null)
                return Default(schema, node);
            BsonValue parsed = DocumentEditor.ParseValue(json);
            // A field the models do not describe keeps the types it had, as the raw editor does.
            if (node is null || node.Kind == "any")
                return DocumentEditor.PreserveTypes(original, parsed);
            return Coerce(schema, parsed, node, where);
        }

        /// <summary>Turns <paramref name="value"/> into the stored type of <paramref name="node"/>, all the way down.</summary>
        public static BsonValue Coerce(SchemaView schema, BsonValue value, SchemaNode? node, string where)
        {
            if (node is null || node.Kind == "any")
                return value;
            if (value.IsBsonNull)
            {
                if (node.Nullable)
                    return value;
                throw Bad(where, node);
            }
            switch (node.Kind)
            {
                case "int32":
                    return Integer(value, int.MinValue, int.MaxValue, where, node) is long i32 ? new BsonInt32((int)i32) : throw Bad(where, node);
                case "int64":
                    return Integer(value, long.MinValue, long.MaxValue, where, node) is long i64 ? new BsonInt64(i64) : throw Bad(where, node);
                case "double":
                    if (value.IsNumeric)
                        return new BsonDouble(value.ToDouble());
                    if (value.IsString && double.TryParse(value.AsString, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                        return new BsonDouble(d);
                    throw Bad(where, node);
                case "decimal":
                    if (value.IsNumeric)
                        return new BsonDecimal128(value.ToDecimal128());
                    if (value.IsString && decimal.TryParse(value.AsString, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal m))
                        return new BsonDecimal128(m);
                    throw Bad(where, node);
                case "bool":
                    if (value.IsBoolean)
                        return value;
                    if (value.IsString && bool.TryParse(value.AsString, out bool b))
                        return new BsonBoolean(b);
                    throw Bad(where, node);
                case "string":
                    return value.IsString ? value : throw Bad(where, node);
                case "date":
                    if (value.IsValidDateTime)
                        return value;
                    if (value.IsString && DateTime.TryParse(value.AsString, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime date))
                        return new BsonDateTime(date);
                    if (value.IsInt64 || value.IsInt32)
                        return new BsonDateTime(value.ToInt64());
                    throw Bad(where, node);
                case "objectid":
                    if (value.IsObjectId)
                        return value;
                    if (value.IsString && ObjectId.TryParse(value.AsString, out ObjectId oid))
                        return new BsonObjectId(oid);
                    throw Bad(where, node);
                case "binary":
                    return value.IsBsonBinaryData ? value : throw Bad(where, node);
                case "enum":
                    return EnumValueOf(value, node, where);
                case "object":
                {
                    if (!value.IsBsonDocument)
                        throw Bad(where, node);
                    SchemaType? type = node.Type is not null && schema.Types.TryGetValue(node.Type, out SchemaType? t) ? t : null;
                    BsonDocument result = new();
                    foreach (BsonElement element in value.AsBsonDocument)
                        result.Add(element.Name, Coerce(schema, element.Value, type?.Fields.FirstOrDefault(f => f.Name == element.Name)?.Node, where + "." + element.Name));
                    return result;
                }
                case "array":
                {
                    if (!value.IsBsonArray)
                        throw Bad(where, node);
                    BsonArray result = new();
                    int n = 0;
                    foreach (BsonValue item in value.AsBsonArray)
                        result.Add(Coerce(schema, item, node.Item, $"{where}.{n++}"));
                    return result;
                }
                case "map":
                    return Map(schema, value, node, where);
                case "pair":
                {
                    if (!value.IsBsonDocument)
                        throw Bad(where, node);
                    BsonDocument pair = value.AsBsonDocument;
                    BsonDocument result = new();
                    foreach (BsonElement element in pair)
                        result.Add(element.Name, element.Name == "k" ? Coerce(schema, element.Value, node.Key, where + ".k")
                            : element.Name == "v" ? Coerce(schema, element.Value, node.Value, where + ".v") : element.Value);
                    return result;
                }
                case "pairArray":
                {
                    if (!value.IsBsonArray || value.AsBsonArray.Count != 2)
                        throw Bad(where, node);
                    return new BsonArray { Coerce(schema, value[0], node.Key, where + ".0"), Coerce(schema, value[1], node.Value, where + ".1") };
                }
                default:
                    return value;
            }
        }

        private static BsonValue Map(SchemaView schema, BsonValue value, SchemaNode node, string where)
        {
            switch (node.Rep)
            {
                case "document":
                {
                    if (!value.IsBsonDocument)
                        throw Bad(where, node);
                    BsonDocument result = new();
                    foreach (BsonElement element in value.AsBsonDocument)
                    {
                        if (node.Key is { Kind: "int32" or "int64" } && !long.TryParse(element.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                            throw new EditRejected("bad-value", $"{where}: the key '{element.Name}' must be a number.");
                        result.Add(element.Name, Coerce(schema, element.Value, node.Value, where + "." + element.Name));
                    }
                    return result;
                }
                case "arrayOfDocuments":
                case "arrayOfArrays":
                {
                    if (!value.IsBsonArray)
                        throw Bad(where, node);
                    SchemaNode? item = ItemNode(node);
                    BsonArray result = new();
                    int n = 0;
                    foreach (BsonValue entry in value.AsBsonArray)
                        result.Add(Coerce(schema, entry, item, $"{where}.{n++}"));
                    return result;
                }
                default:
                    return value;
            }
        }

        private static long? Integer(BsonValue value, long min, long max, string where, SchemaNode node)
        {
            long n;
            if (value.IsInt32 || value.IsInt64)
                n = value.ToInt64();
            else if (value.IsDouble && Math.Floor(value.AsDouble) == value.AsDouble && value.AsDouble >= long.MinValue && value.AsDouble <= long.MaxValue)
                n = (long)value.AsDouble;
            else if (value.IsDecimal128 && decimal.Truncate(value.ToDecimal()) == value.ToDecimal())
                n = (long)value.ToDecimal();
            else if (value.IsString && long.TryParse(value.AsString.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                n = parsed;
            else
                return null;
            if (n < min || n > max)
                throw new EditRejected("bad-value", $"{where}: {n} is out of range for {node.Kind}.");
            return n;
        }

        private static BsonValue EnumValueOf(BsonValue value, SchemaNode node, string where)
        {
            IReadOnlyList<EnumValue> values = node.Values ?? [];
            EnumValue? match = null;
            if (value.IsString)
                match = values.FirstOrDefault(v => v.Name == value.AsString)
                    ?? (long.TryParse(value.AsString, out long parsed) ? values.FirstOrDefault(v => v.Value == parsed) : null);
            else if (value.IsNumeric && Math.Floor(value.ToDouble()) == value.ToDouble())
                match = values.FirstOrDefault(v => v.Value == value.ToInt64());
            if (match is null)
                throw new EditRejected("bad-value", $"{where}: not one of {string.Join(", ", values.Select(v => v.Name).Take(20))}.");
            return node.Stored switch
            {
                "string" => new BsonString(match.Name),
                "int64" => new BsonInt64(match.Value),
                _ => new BsonInt32((int)match.Value),
            };
        }

        private static EditRejected Bad(string where, SchemaNode node) => new("bad-value", $"{where}: expected {node.Kind}.");

        /// <summary>The value a new entry starts with: the model's own new object, an empty list, zero.</summary>
        public static BsonValue Default(SchemaView schema, SchemaNode? node)
        {
            switch (node?.Kind)
            {
                case "int32": return new BsonInt32(0);
                case "int64": return new BsonInt64(0);
                case "double": return new BsonDouble(0);
                case "decimal": return new BsonDecimal128(0m);
                case "bool": return BsonBoolean.False;
                case "string": return new BsonString("");
                case "date": return new BsonDateTime(DateTime.UnixEpoch);
                case "objectid": return new BsonObjectId(ObjectId.GenerateNewId());
                case "enum":
                    return node.Values is { Count: > 0 } values
                        ? EnumValueOf(new BsonInt64(values[0].Value), node, "")
                        : new BsonInt32(0);
                case "array": return new BsonArray();
                case "map": return node.Rep == "document" ? new BsonDocument() : new BsonArray();
                case "pair": return new BsonDocument { { "k", Default(schema, node.Key) }, { "v", Default(schema, node.Value) } };
                case "pairArray": return new BsonArray { Default(schema, node.Key), Default(schema, node.Value) };
                case "object":
                {
                    Type? type = node.Type is null ? null : TypeByKey(node.Type);
                    if (type is not null)
                    {
                        try
                        {
                            object? instance = Activator.CreateInstance(type, nonPublic: true);
                            if (instance is not null)
                                return instance.ToBsonDocument(type);
                        }
                        catch (Exception)
                        {
                        }
                    }
                    return new BsonDocument();
                }
                default: return BsonNull.Value;
            }
        }

        private static readonly ConcurrentDictionary<string, Type?> TypesByKey = new();

        private static Type? TypeByKey(string key) => TypesByKey.GetOrAdd(key, k =>
            AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name?.StartsWith("AscNet", StringComparison.Ordinal) == true)
                .Select(a => a.GetType(k, throwOnError: false)).FirstOrDefault(t => t is not null));
    }
}
