using System.Text.Json.Serialization;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.character.grade;
using AscNet.Table.V2.share.character.quality;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.fashion;
using AscNet.Table.V2.share.item;
using AscNet.Table.V2.share.player;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Common.Database.Transfer
{
    /// <summary>One table row as the database tool lists it: enough to find it by name and to label an id.</summary>
    public sealed record CatalogEntry(int Id, string Name, string? Detail, int Type, int Quality, long Max, int Owner, bool Coating);

    public sealed record ProfileView(long Uid, string? Name, long Level, long MaxLevel, long HonorLevel, long MaxHonorLevel, string? Sign,
        long CreateTime, long LastLoginTime);

    public sealed record ItemView(int Id, string Name, int Type, int Quality, long Count, long Max, bool Coating)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Description { get; init; }
    }

    public sealed record CharacterView(uint Id, string Name, string? Detail, int Level, int MaxLevel, int Quality, IReadOnlyList<int> Qualities,
        int Grade, IReadOnlyList<int> Grades, int LiberateLv, int Star, string? GradeName);

    public sealed record EquipView(uint Id, uint TemplateId, string Name, int Type, int Site, int Quality, int Level, int MaxLevel,
        int Breakthrough, IReadOnlyList<int> Breakthroughs, int CharacterId, string? Wearer, bool Locked)
    {
        /// <summary>The level cap at each of <see cref="Breakthroughs"/>, so the page can cap the level as the breakthrough changes.</summary>
        public IReadOnlyList<int> LevelCaps => Breakthroughs.Select(step => Character.ResolveEquipBreakThrough(TemplateId, step)?.LevelLimit ?? 1).ToList();
    }

    public sealed record PlayerView(ProfileView Profile, IReadOnlyList<ItemView> Currencies, IReadOnlyList<ItemView> Items,
        IReadOnlyList<CharacterView> Characters, IReadOnlyList<EquipView> Equips, bool HasInventory, bool HasCharacters,
        IReadOnlyList<long> Fashions, int EquipCount);

    /// <summary>
    /// The player page of the database tool. Reads go straight to the documents and change nothing; writes go through the
    /// server's own helpers (<see cref="Inventory.Do"/>, <see cref="Character.AddCharacter"/>, <see cref="Character.AddEquip"/>)
    /// so a player's data stays what the game expects, and each write is journaled in the tool's history so it can be undone.
    /// Callers run writes only while nobody is playing (see <see cref="DbMaintenance"/>).
    /// </summary>
    public static class PlayerEditor
    {
        public const int MaxNameLength = 32;
        public const int MaxSignLength = 200;

        /// <summary>The balances a player looks for first, in the order the game's top bar shows them.</summary>
        public static readonly int[] CurrencyIds =
        [
            Inventory.Coin, Inventory.FreeGem, Inventory.PaidGem, Inventory.HongKa, Inventory.ActionPoint, Inventory.SkillPoint,
            Inventory.TeamExp, Inventory.DormCoin, Inventory.FurnitureCoin, Inventory.BaseEquipCoin,
        ];

        public static readonly string[] CatalogKinds = ["item", "character", "equip", "fashion"];

        private static readonly Lazy<Dictionary<int, ItemTable>> Items = new(() =>
            TableReaderV2.Parse<ItemTable>().GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First()));

        private static readonly Lazy<Dictionary<int, CharacterTable>> Characters = new(() =>
            TableReaderV2.Parse<CharacterTable>().GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First()));

        private static readonly Lazy<Dictionary<int, EquipTable>> Equips = new(() =>
            TableReaderV2.Parse<EquipTable>().GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First()));

        private static readonly Lazy<Dictionary<int, int[]>> QualitiesByCharacter = new(() =>
            TableReaderV2.Parse<CharacterQualityTable>().GroupBy(x => x.CharacterId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Quality).Distinct().Order().ToArray()));

        private static readonly Lazy<Dictionary<int, int[]>> GradesByCharacter = new(() =>
            TableReaderV2.Parse<CharacterGradeTable>().GroupBy(x => x.CharacterId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Grade).Distinct().Order().ToArray()));

        private static readonly Lazy<Dictionary<(int CharacterId, int Grade), string>> GradeNames = new(() =>
            TableReaderV2.Parse<CharacterGradeTable>().GroupBy(x => (x.CharacterId, x.Grade))
                .ToDictionary(g => g.Key, g => g.First().GradeName));

        private static readonly Lazy<Dictionary<int, int[]>> BreakthroughsByEquip = new(() =>
            TableReaderV2.Parse<EquipBreakThroughTable>().GroupBy(x => x.EquipId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Times).Distinct().Order().ToArray()));

        private static readonly Lazy<Dictionary<int, int>> CharacterMaxLevelByTemplate = new(() =>
            Character.characterLevelUpTemplates.GroupBy(x => x.Type).ToDictionary(g => g.Key, g => g.Max(x => x.Level)));

        private static readonly Lazy<long> MaxPlayerLevel = new(() =>
            TableReaderV2.Parse<PlayerTable>().Select(x => (long)x.Level).DefaultIfEmpty(1).Max());

        private static readonly Lazy<long> MaxHonorLevel = new(() =>
            TableReaderV2.Parse<HonorLevelTable>().Select(x => (long)x.HonorLevel).DefaultIfEmpty(1).Max());

        private static readonly Lazy<Dictionary<string, IReadOnlyList<CatalogEntry>>> Catalogs = new(BuildCatalogs);

        private static IMongoDatabase Db => Common.db;

        public static IReadOnlyList<CatalogEntry> Catalog(string kind) =>
            Catalogs.Value.TryGetValue(kind, out IReadOnlyList<CatalogEntry>? entries)
                ? entries
                : throw new EditRejected("bad-kind", $"'{kind}' is not one of {string.Join(", ", CatalogKinds)}.");

        private static Dictionary<string, IReadOnlyList<CatalogEntry>> BuildCatalogs()
        {
            List<CatalogEntry> items = Items.Value.Values.OrderBy(x => x.Id)
                .Select(x => new CatalogEntry(x.Id, Text(x.Name, x.Id), null, x.ItemType, x.Quality, Inventory.GetMaxCount(x), 0, IsCoating(x)))
                .ToList();
            List<CatalogEntry> characters = Characters.Value.Values.Where(x => Character.IsOwnableCharacter((uint)x.Id)).OrderBy(x => x.Id)
                .Select(x => new CatalogEntry(x.Id, Text(x.Name, x.Id), x.TradeName, x.Type,
                    QualitiesByCharacter.Value.GetValueOrDefault(x.Id)?.FirstOrDefault() ?? 0, CharacterMaxLevel(x.Id), 0, false))
                .ToList();
            List<CatalogEntry> equips = Equips.Value.Values.Where(x => Character.ResolveEquipTemplate((uint)x.Id) is not null).OrderBy(x => x.Id)
                .Select(x => new CatalogEntry(x.Id, Text(x.Name, x.Id), CharacterName(x.CharacterId), x.Type, x.Quality, 0, x.CharacterId, false))
                .ToList();
            List<CatalogEntry> fashions = TableReaderV2.Parse<FashionTable>().GroupBy(x => x.Id).Select(g => g.First()).OrderBy(x => x.Id)
                .Select(x => new CatalogEntry(x.Id, Text(x.Name, x.Id), CharacterName(x.CharacterId), 0, x.Quality, 0, x.CharacterId, false))
                .ToList();
            return new Dictionary<string, IReadOnlyList<CatalogEntry>>
            {
                ["item"] = items,
                ["character"] = characters,
                ["equip"] = equips,
                ["fashion"] = fashions,
            };
        }

        private static string Text(string? name, int id) => string.IsNullOrWhiteSpace(name) ? "#" + id : name.Trim();

        private static string? CharacterName(int id) =>
            id > 0 && Characters.Value.TryGetValue(id, out CharacterTable? row) ? Text(row.Name, id) + (string.IsNullOrWhiteSpace(row.TradeName) ? "" : " · " + row.TradeName) : null;

        private static bool IsCoating(ItemTable item) =>
            item.ItemType == (int)ItemType.WeaponFashion && item.SubTypeParams.Count > 0 && item.SubTypeParams[0] > 0;

        private static int CharacterMaxLevel(int characterId) =>
            Characters.Value.TryGetValue(characterId, out CharacterTable? row)
                ? CharacterMaxLevelByTemplate.Value.GetValueOrDefault(row.LevelUpTemplateId, 1)
                : 1;

        private static int EquipMaxLevel(uint templateId, int breakthrough) =>
            Character.ResolveEquipBreakThrough(templateId, breakthrough)?.LevelLimit ?? 1;

        // ---- reading ----

        /// <summary>
        /// The player as the tool's screens show them. <paramref name="withEquips"/> false leaves the equipment list out
        /// (only <see cref="PlayerView.EquipCount"/> is filled): it is most of the answer and only the search needs it.
        /// </summary>
        public static PlayerView Read(long uid, bool withEquips = true)
        {
            BsonDocument player = PlayerDocument(uid);
            BsonDocument data = player["player_data"].AsBsonDocument;
            ProfileView profile = new(uid, Str(data, "Name"), Long(data, "Level"), MaxPlayerLevel.Value, Long(data, "HonorLevel"), MaxHonorLevel.Value,
                Str(data, "Sign"), Long(data, "CreateTime"), Long(data, "LastLoginTime"));

            BsonDocument? inventory = Db.GetCollection<BsonDocument>("inventory").Find(new BsonDocument("uid", uid)).FirstOrDefault();
            Dictionary<int, long> counts = new();
            if (inventory?.GetValue("items", BsonNull.Value) is BsonArray stacks)
                foreach (BsonDocument stack in stacks.OfType<BsonDocument>())
                {
                    int id = (int)IdOf(stack);
                    counts[id] = counts.GetValueOrDefault(id) + Long(stack, "Count");
                }
            ItemView View(int id, long count)
            {
                Items.Value.TryGetValue(id, out ItemTable? row);
                return new ItemView(id, row is null ? "#" + id : Text(row.Name, id), row?.ItemType ?? 0, row?.Quality ?? 0, count,
                    Inventory.GetMaxCount(row), row is not null && IsCoating(row))
                    { Description = row?.Description };
            }
            List<ItemView> currencies = CurrencyIds.Where(Items.Value.ContainsKey)
                .Select(id => View(id, counts.GetValueOrDefault(id))).ToList();
            List<ItemView> items = counts.OrderBy(x => x.Key).Select(x => View(x.Key, x.Value)).ToList();

            BsonDocument? characters = Db.GetCollection<BsonDocument>("characters").Find(new BsonDocument("uid", uid)).FirstOrDefault();
            List<CharacterView> owned = new();
            if (characters?.GetValue("characters", BsonNull.Value) is BsonArray list)
                foreach (BsonDocument c in list.OfType<BsonDocument>())
                {
                    int id = (int)IdOf(c);
                    Characters.Value.TryGetValue(id, out CharacterTable? row);
                    int grade = (int)Long(c, "Grade");
                    owned.Add(new CharacterView((uint)id, row is null ? "#" + id : Text(row.Name, id), row?.TradeName, (int)Long(c, "Level"),
                        CharacterMaxLevel(id), (int)Long(c, "Quality"), QualitiesByCharacter.Value.GetValueOrDefault(id) ?? [],
                        grade, GradesByCharacter.Value.GetValueOrDefault(id) ?? [], (int)Long(c, "LiberateLv"), (int)Long(c, "Star"),
                        GradeNames.Value.GetValueOrDefault((id, grade))));
                }
            List<EquipView> equips = new();
            int equipCount = characters?.GetValue("equips", BsonNull.Value) is BsonArray all ? all.OfType<BsonDocument>().Count() : 0;
            if (withEquips && characters?.GetValue("equips", BsonNull.Value) is BsonArray equipList)
                foreach (BsonDocument e in equipList.OfType<BsonDocument>())
                {
                    uint template = (uint)Long(e, "TemplateId");
                    int breakthrough = (int)Long(e, "Breakthrough");
                    int wearer = (int)Long(e, "CharacterId");
                    Equips.Value.TryGetValue((int)template, out EquipTable? row);
                    equips.Add(new EquipView((uint)IdOf(e), template, row is null ? "#" + template : Text(row.Name, (int)template),
                        row?.Type ?? 0, row?.Site ?? 0, row?.Quality ?? 0, (int)Long(e, "Level"), EquipMaxLevel(template, breakthrough), breakthrough,
                        BreakthroughsByEquip.Value.GetValueOrDefault((int)template) ?? [], wearer, CharacterName(wearer),
                        e.GetValue("IsLock", false).ToBoolean()));
                }
            List<long> fashions = characters?.GetValue("fashions", BsonNull.Value) is BsonArray fashionList
                ? fashionList.OfType<BsonDocument>().Select(IdOf).Where(id => id > 0).Distinct().Order().ToList()
                : new();
            return new PlayerView(profile, currencies, items, owned.OrderBy(x => x.Id).ToList(), equips.OrderBy(x => x.Id).ToList(),
                inventory is not null, characters is not null, fashions, equipCount);
        }

        /// <summary>The driver stores a nested class's <c>Id</c> property as <c>_id</c>; older or hand-made documents may say <c>Id</c>.</summary>
        public static long IdOf(BsonDocument doc) =>
            doc.GetValue("_id", BsonNull.Value) is { IsNumeric: true } id ? id.ToInt64() : Long(doc, "Id");

        private static BsonDocument PlayerDocument(long uid) =>
            Db.GetCollection<BsonDocument>("players").Find(Builders<BsonDocument>.Filter.Or(
                    Builders<BsonDocument>.Filter.Eq("player_data._id", uid), Builders<BsonDocument>.Filter.Eq("player_data.Id", uid))).FirstOrDefault()
                ?? throw new EditRejected("no-player", $"There is no player {uid}.");

        private static long Long(BsonDocument doc, string name) =>
            doc.GetValue(name, BsonNull.Value) is { IsNumeric: true } v ? v.ToInt64() : 0;

        private static string? Str(BsonDocument doc, string name) =>
            doc.GetValue(name, BsonNull.Value) is { IsString: true } v ? v.AsString : null;

        // ---- writing ----

        /// <summary>Changes the profile fields given (null leaves a field as it is).</summary>
        public static void SetProfile(long uid, string? name, string? sign, long? level, long? honorLevel)
        {
            BsonDocument update = new();
            List<string> notes = new();
            if (name is not null)
            {
                string trimmed = name.Trim();
                if (trimmed.Length == 0 || trimmed.Length > MaxNameLength)
                    throw new EditRejected("bad-name", $"The name must be 1-{MaxNameLength} characters.");
                update["player_data.Name"] = trimmed;
                notes.Add("name");
            }
            if (sign is not null)
            {
                if (sign.Length > MaxSignLength)
                    throw new EditRejected("bad-sign", $"The signature must be at most {MaxSignLength} characters.");
                update["player_data.Sign"] = sign;
                notes.Add("sign");
            }
            if (level is not null)
            {
                if (level < 1 || level > MaxPlayerLevel.Value)
                    throw new EditRejected("bad-level", $"The level must be 1-{MaxPlayerLevel.Value}.");
                update["player_data.Level"] = new BsonInt64(level.Value);
                notes.Add("level " + level);
            }
            if (honorLevel is not null)
            {
                if (honorLevel < 1 || honorLevel > MaxHonorLevel.Value)
                    throw new EditRejected("bad-honor-level", $"The honor level must be 1-{MaxHonorLevel.Value}.");
                update["player_data.HonorLevel"] = new BsonInt64(honorLevel.Value);
                notes.Add("honor level " + honorLevel);
            }
            if (update.ElementCount == 0)
                throw new EditRejected("missing", "Nothing to change.");
            ObjectId id = PlayerDocument(uid)["_id"].AsObjectId;
            Journaled("players", id, $"player {uid}: " + string.Join(", ", notes), () =>
                Db.GetCollection<BsonDocument>("players").UpdateOne(new BsonDocument("_id", id), new BsonDocument("$set", update)));
        }

        /// <summary>Sets how many of an item the player holds, kept within the game's limit for that item.</summary>
        public static long SetItemCount(long uid, int itemId, long count)
        {
            ItemTable row = Items.Value.GetValueOrDefault(itemId) ?? throw new EditRejected("bad-item", $"There is no item {itemId}.");
            if (IsCoating(row))
                throw new EditRejected("coating-item", "A weapon coating is not kept in the bag; it unlocks a weapon fashion instead.");
            if (!Inventory.IsValidClientItemId(itemId))
                throw new EditRejected("bad-item", $"Item {itemId} is not one the game shows.");
            if (count < 0 || count > int.MaxValue)
                throw new EditRejected("bad-count", "The count must be 0 or more.");
            long result = 0;
            Inventory inventory = LoadInventory(uid);
            Journaled("inventory", inventory.Id, $"player {uid}: item {itemId} → {count}", () =>
            {
                long current = inventory.Items.Where(x => x.Id == itemId).Select(x => x.Count).FirstOrDefault();
                long target = Math.Min(count, Inventory.GetMaxCount(row));
                // An edit is not spending: keep the totals that spending events count from.
                Dictionary<string, long> spent = new(inventory.SpentTotals);
                Item item = inventory.Do(itemId, (int)Math.Clamp(target - current, int.MinValue, int.MaxValue));
                inventory.SpentTotals = spent;
                result = item.Count;
                inventory.SaveChecked();
            });
            return result;
        }

        public static void RemoveItem(long uid, int itemId)
        {
            Inventory inventory = LoadInventory(uid);
            if (!inventory.Items.Any(x => x.Id == itemId))
                throw new EditRejected("not-owned", $"Player {uid} has no item {itemId}.");
            Journaled("inventory", inventory.Id, $"player {uid}: item {itemId} removed", () =>
            {
                inventory.Items.RemoveAll(x => x.Id == itemId);
                inventory.ItemRecycleBatches.Remove(itemId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                inventory.InvalidateItemIndex();
                inventory.SaveChecked();
            });
        }

        public static void AddCharacter(long uid, int characterId)
        {
            if (!Characters.Value.ContainsKey(characterId) || !Character.IsOwnableCharacter((uint)characterId))
                throw new EditRejected("bad-character", $"There is no character {characterId} a player can own.");
            Character character = LoadCharacters(uid);
            if (character.Characters.Any(x => x.Id == characterId))
                throw new EditRejected("already-owned", "The player already has this character.");
            Journaled("characters", character.Id, $"player {uid}: character {characterId} added", () =>
            {
                try
                {
                    character.AddCharacter((uint)characterId);
                }
                catch (ServerCodeException ex)
                {
                    throw new EditRejected("bad-character", ex.Message);
                }
                character.SaveChecked();
            });
        }

        /// <summary>Sets a character's level, quality or grade to a value its tables allow.</summary>
        public static void SetCharacter(long uid, int characterId, int? level, int? quality, int? grade)
        {
            Character character = LoadCharacters(uid);
            CharacterData data = character.Characters.FirstOrDefault(x => x.Id == characterId)
                ?? throw new EditRejected("not-owned", $"Player {uid} has no character {characterId}.");
            int maxLevel = CharacterMaxLevel(characterId);
            if (level is not null && (level < 1 || level > maxLevel))
                throw new EditRejected("bad-level", $"The level must be 1-{maxLevel}.");
            int[] qualities = QualitiesByCharacter.Value.GetValueOrDefault(characterId) ?? [];
            if (quality is not null && !qualities.Contains(quality.Value))
                throw new EditRejected("bad-quality", $"The quality must be one of {string.Join(", ", qualities)}.");
            int[] grades = GradesByCharacter.Value.GetValueOrDefault(characterId) ?? [];
            if (grade is not null && !grades.Contains(grade.Value))
                throw new EditRejected("bad-grade", $"The grade must be one of {string.Join(", ", grades)}.");
            if (level is null && quality is null && grade is null)
                throw new EditRejected("missing", "Nothing to change.");
            List<int> gatherRewards = PlayerDocument(uid).GetValue("gather_rewards", BsonNull.Value) is BsonArray gathered
                ? gathered.Where(x => x.IsNumeric).Select(x => x.ToInt32()).ToList()
                : [];
            Journaled("characters", character.Id, $"player {uid}: character {characterId}", () =>
            {
                if (level is not null)
                {
                    data.Level = level.Value;
                    data.Exp = 0;
                }
                if (quality is not null && quality != data.Quality)
                {
                    data.Quality = quality.Value;
                    data.Star = 0;
                    character.UnlockQualityGatedSkills(data, gatherRewards);
                }
                if (grade is not null)
                    data.Grade = grade.Value;
                character.SaveChecked();
            });
        }

        public static uint AddEquip(long uid, int templateId)
        {
            if (Character.ResolveEquipTemplate((uint)Math.Max(0, templateId)) is null)
                throw new EditRejected("bad-equip", $"There is no equipment {templateId} a player can own.");
            Character character = LoadCharacters(uid);
            uint added = 0;
            Journaled("characters", character.Id, $"player {uid}: equipment {templateId} added", () =>
            {
                added = character.AddEquip((uint)templateId)!.Id;
                character.SaveChecked();
            });
            return added;
        }

        public static void SetEquip(long uid, uint equipId, int? level, int? breakthrough)
        {
            Character character = LoadCharacters(uid);
            EquipData equip = character.Equips.FirstOrDefault(x => x.Id == equipId)
                ?? throw new EditRejected("not-owned", $"Player {uid} has no equipment {equipId}.");
            int[] allowed = BreakthroughsByEquip.Value.GetValueOrDefault((int)equip.TemplateId) ?? [0];
            if (breakthrough is not null && !allowed.Contains(breakthrough.Value))
                throw new EditRejected("bad-breakthrough", $"The breakthrough must be one of {string.Join(", ", allowed)}.");
            int maxLevel = EquipMaxLevel(equip.TemplateId, breakthrough ?? equip.Breakthrough);
            if (level is not null && (level < 1 || level > maxLevel))
                throw new EditRejected("bad-level", $"The level must be 1-{maxLevel}.");
            if (level is null && breakthrough is null)
                throw new EditRejected("missing", "Nothing to change.");
            Journaled("characters", character.Id, $"player {uid}: equipment {equipId}", () =>
            {
                if (breakthrough is not null)
                    equip.Breakthrough = breakthrough.Value;
                // A lower breakthrough lowers the level cap; the level follows it down.
                equip.Level = Math.Min(level ?? equip.Level, maxLevel);
                equip.Exp = 0;
                character.SaveChecked();
            });
        }

        public static void RemoveEquip(long uid, uint equipId)
        {
            Character character = LoadCharacters(uid);
            EquipData equip = character.Equips.FirstOrDefault(x => x.Id == equipId)
                ?? throw new EditRejected("not-owned", $"Player {uid} has no equipment {equipId}.");
            if (equip.CharacterId != 0)
                throw new EditRejected("equipped", "Take the equipment off its character in the game first.");
            // A saved team or chip group that names a missing piece is what the game's own dismantling refuses to leave behind.
            Player? owner = Player.TryFromPlayerId(uid);
            if (owner is not null && (owner.IsEquipInTeamPrefab(equipId) || owner.IsEquipInChipGroup(equipId)))
                throw new EditRejected("in-team", "This equipment is in a saved team or chip group; take it out of it in the game first.");
            Journaled("characters", character.Id, $"player {uid}: equipment {equipId} removed", () =>
            {
                character.Equips.Remove(equip);
                character.SaveChecked();
            });
        }

        private static Inventory LoadInventory(long uid)
        {
            PlayerDocument(uid);
            return Inventory.collection.Find(Builders<Inventory>.Filter.Eq(x => x.Uid, uid)).FirstOrDefault()
                ?? throw new EditRejected("no-game-data", "This player has not entered the game yet, so there is no bag to change.");
        }

        private static Character LoadCharacters(long uid)
        {
            PlayerDocument(uid);
            return Character.collection.Find(Builders<Character>.Filter.Eq(x => x.Uid, uid)).FirstOrDefault()
                ?? throw new EditRejected("no-game-data", "This player has not entered the game yet, so there are no characters to change.");
        }

        /// <summary>Runs <paramref name="change"/> and journals the document as it was before and after.</summary>
        private static void Journaled(string collection, ObjectId id, string note, Action change) =>
            JournalDocuments(note, [(collection, id)], change);

        /// <summary>
        /// Runs <paramref name="change"/> and journals each listed document that it changed, once, as it was before and after,
        /// so the history tab can undo a bulk step document by document.
        /// </summary>
        public static int JournalDocuments(string note, IReadOnlyList<(string Collection, ObjectId Id)> documents, Action change)
        {
            List<(string Collection, ObjectId Id, BsonDocument Before)> snapshots = new();
            foreach ((string collection, ObjectId id) in documents.Distinct())
            {
                BsonDocument before = Db.GetCollection<BsonDocument>(collection).Find(new BsonDocument("_id", id)).FirstOrDefault()
                    ?? throw new EditRejected("not-found", "The document no longer exists.");
                snapshots.Add((collection, id, before));
            }
            try
            {
                change();
            }
            catch
            {
                // A step that saved one document and then failed (a refusal after the game's own handler saved, a later save
                // that threw) must not leave that document changed with nothing in the history: put every listed document
                // back as it was, then report the failure.
                foreach ((string collection, ObjectId id, BsonDocument before) in snapshots)
                {
                    IMongoCollection<BsonDocument> target = Db.GetCollection<BsonDocument>(collection);
                    if (!before.Equals(target.Find(new BsonDocument("_id", id)).FirstOrDefault()))
                        target.ReplaceOne(new BsonDocument("_id", id), before, new ReplaceOptions { IsUpsert = true });
                }
                throw;
            }
            int changed = 0;
            foreach ((string collection, ObjectId id, BsonDocument before) in snapshots)
            {
                BsonDocument after = Db.GetCollection<BsonDocument>(collection).Find(new BsonDocument("_id", id)).FirstOrDefault()
                    ?? throw new EditRejected("not-found", "The document no longer exists.");
                if (after.Equals(before))
                    continue;
                DocumentEditor.Record(Db, "update", collection, id, before, after, note);
                changed++;
            }
            return changed;
        }

        /// <summary>A weapon coating is a ticket for a weapon fashion, not something the bag holds.</summary>
        public static bool IsCoatingItem(int itemId) => Items.Value.TryGetValue(itemId, out ItemTable? row) && IsCoating(row);
    }
}
