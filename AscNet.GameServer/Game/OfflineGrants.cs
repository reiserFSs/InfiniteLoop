using AscNet.Common.Database;
using AscNet.Common.Database.Transfer;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.chat;
using AscNet.Table.V2.share.dormitory.furniture;
using AscNet.Table.V2.share.fashion;
using AscNet.Table.V2.share.headportrait;
using AscNet.Table.V2.share.item;
using AscNet.Table.V2.share.medal;
using AscNet.Table.V2.share.nameplate;
using AscNet.Table.V2.share.reward;
using AscNet.Table.V2.share.scoretitle;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace AscNet.GameServer.Game;

/// <summary>
/// The database tool's grants for a player who is not in the game: items added one by one, mail with attachments, and
/// cosmetics unlocked or removed. Grants go through the game's own reward path (<see cref="RewardHandler"/>) and the
/// <c>/unlock</c> rules (<see cref="Cosmetics"/>), so the player gets exactly what the game would give; every change is
/// journaled in the tool's history so it can be undone. Callers run writes only while nobody is playing
/// (see <see cref="DbMaintenance"/>).
/// </summary>
public static class OfflineGrants
{
    public const int MaxBatch = 100;
    public const int MaxItemCount = 999_999_999;
    public const int MaxMailGoods = 20;
    public const int MaxMailTitle = 64;
    public const int MaxMailSender = 32;
    public const int MaxMailContent = 2000;
    public const int MaxMailDays = 365;

    // ---- items, one by one ----

    /// <summary>Something a grant turned into instead of (or besides) the item asked for, e.g. a coating's weapon outfit.</summary>
    public sealed record Converted(string Type, int Id, int Count);

    /// <summary>
    /// One requested item: how many the bag held before and after, the game's limit, whether the count was cut to that
    /// limit, and what else the grant became.
    /// </summary>
    public sealed record ItemLine(int Id, int Requested, long Before, long After, long Max, bool Clamped, IReadOnlyList<Converted> Became);

    public sealed record ItemsOutcome(IReadOnlyList<ItemLine> Lines, int Documents);

    private static readonly Lazy<Dictionary<int, ItemTable>> ItemRows = new(() =>
        TableReaderV2.Parse<ItemTable>().GroupBy(row => row.Id).ToDictionary(group => group.Key, group => group.First()));

    /// <summary>
    /// Adds each item to the player as the game grants it (a pick-up from a reward): counts add to what the bag holds and
    /// stop at the item's limit, a weapon coating unlocks its weapon outfit, and items the game never keeps in the bag
    /// become what they stand for. All or nothing: if one item is refused, nothing is saved.
    /// </summary>
    public static ItemsOutcome AddItems(long uid, IReadOnlyList<(int Id, int Count)> entries)
    {
        if (entries.Count == 0)
            throw new EditRejected("missing", "Pick at least one item.");
        if (entries.Count > MaxBatch)
            throw new EditRejected("too-many", $"Add at most {MaxBatch} items at a time.");
        foreach ((int id, int count) in entries)
        {
            if (!ItemRows.Value.ContainsKey(id) || !Inventory.IsValidClientItemId(id))
                throw new EditRejected("bad-item", $"There is no item {id}.");
            if (count < 1 || count > MaxItemCount)
                throw new EditRejected("bad-count", $"The count for item {id} must be 1 to {MaxItemCount}.");
        }

        List<ItemLine> lines = [];
        string note = entries.Count == 1
            ? $"player {uid}: added item {entries[0].Id} ×{entries[0].Count}"
            : $"player {uid}: added {entries.Count} items";
        OfflinePlayerBuild.Outcome outcome = OfflinePlayerBuild.Run(uid, note, session => SaveChanged(session, () =>
        {
            foreach ((int id, int count) in entries)
            {
                long before = Held(session, id);
                RewardApplicationResult result;
                try
                {
                    result = RewardHandler.ApplyRewardsResolved([new Reward { Id = id, Count = count, Type = RewardType.Item }], session);
                }
                catch (InvalidDataException ex)
                {
                    throw new EditRejected("bad-item", $"Item {id} cannot be granted: {ex.Message}");
                }
                long after = Held(session, id);
                bool kept = result.ResolvedRewards.Any(reward => reward.Type == RewardType.Item && reward.Id == id);
                List<Converted> became = result.ResolvedRewards
                    .Where(reward => !(reward.Type == RewardType.Item && reward.Id == id))
                    .Select(reward => new Converted(reward.Type.ToString(), reward.Id, reward.Count))
                    .ToList();
                long max = Inventory.GetMaxCount(ItemRows.Value[id]);
                lines.Add(new ItemLine(id, count, before, after, max, kept && after - before < count, became));
            }
        }));
        return new ItemsOutcome(lines, outcome.Documents);
    }

    private static long Held(Session session, int itemId) =>
        session.inventory.Items.Where(item => item.Id == itemId).Sum(item => item.Count);

    /// <summary>
    /// Runs a change on the loaded documents and saves only those it actually changed, so the history gets no entry for a
    /// document a step left alone. Returns how many documents were saved.
    /// </summary>
    private static int SaveChanged(Session session, Action change)
    {
        BsonDocument player = session.player.ToBsonDocument();
        BsonDocument character = session.character.ToBsonDocument();
        BsonDocument inventory = session.inventory.ToBsonDocument();
        change();
        int saved = 0;
        if (!session.inventory.ToBsonDocument().Equals(inventory)) { session.inventory.SaveChecked(); saved++; }
        if (!session.character.ToBsonDocument().Equals(character)) { session.character.SaveChecked(); saved++; }
        if (!session.player.ToBsonDocument().Equals(player)) { session.player.SaveChecked(); saved++; }
        return saved;
    }

    // ---- mail ----

    public sealed record MailGoodsView(int Type, int TemplateId, int Count);

    public sealed record MailView(string Id, string Sender, string Title, string Content, int Status, long SendTime, long ExpireTime,
        bool Protected, IReadOnlyList<MailGoodsView> Goods);

    /// <summary>The player's stored mails, newest first, as the game will show them at the next login.</summary>
    public static IReadOnlyList<MailView> Mails(long uid)
    {
        BsonDocument doc = PlayerDocument(uid);
        if (!doc.TryGetValue("mails", out BsonValue value) || value is not BsonArray mails)
            return [];
        return mails.OfType<BsonDocument>()
            .Select(mail => BsonSerializer.Deserialize<PlayerMail>(mail))
            .OrderByDescending(mail => mail.SendTime)
            .Select(mail => new MailView(mail.Id, mail.SendName, mail.Title, mail.Content, mail.Status, mail.SendTime, mail.ExpireTime,
                mail.IsForbidDelete,
                (mail.RewardGoodsList ?? []).Select(goods => new MailGoodsView(goods.RewardType, (int)goods.TemplateId, goods.Count)).ToList()))
            .ToList();
    }

    /// <summary>
    /// Stores a mail the way the game stores its own: the player sees it at the next login and collects the attachments in
    /// the mail box (items count against the bag's limits then). Attachments are items, characters, equipment or outfits.
    /// </summary>
    public static string SendMail(long uid, string? sender, string title, string content, int expireDays,
        IReadOnlyList<(int Id, int Count)> goods)
    {
        sender = string.IsNullOrWhiteSpace(sender) ? "Cradle" : sender.Trim();
        title = (title ?? "").Trim();
        content = (content ?? "").Trim();
        if (sender.Length > MaxMailSender)
            throw new EditRejected("bad-sender", $"The sender is at most {MaxMailSender} characters.");
        if (title.Length is 0 or > MaxMailTitle)
            throw new EditRejected("bad-title", $"The title is 1 to {MaxMailTitle} characters.");
        if (content.Length > MaxMailContent)
            throw new EditRejected("bad-content", $"The text is at most {MaxMailContent} characters.");
        if (expireDays is < 0 or > MaxMailDays)
            throw new EditRejected("bad-days", $"Keep the mail 0 (no limit) to {MaxMailDays} days.");
        if (goods.Count > MaxMailGoods)
            throw new EditRejected("too-many", $"Attach at most {MaxMailGoods} things.");

        List<PlayerMailRewardGoods> attachments = [];
        foreach ((int id, int count) in goods)
        {
            if (id <= 0 || count < 1)
                throw new EditRejected("bad-count", $"The count for {id} must be at least 1.");
            RewardType? type = RewardHandler.GetRewardType(new RewardGoodsTable { TemplateId = id, Count = count });
            if (type == RewardType.Item && ItemRows.Value.TryGetValue(id, out ItemTable? row) && count > Inventory.GetMaxCount(row))
                throw new EditRejected("over-limit", $"Item {id} holds at most {Inventory.GetMaxCount(row)}; a mail can carry no more.");
            PlayerMailRewardGoods attachment = new() { RewardType = (int)(type ?? 0), TemplateId = (uint)id, Count = count };
            // The same check the mail box makes when the player collects (MailModule.Claim).
            if (type is null || !MailModule.TryProjectReward(attachment, out _))
                throw new EditRejected("bad-attachment", $"{id} ×{count} cannot be sent by mail (characters, equipment and outfits go one at a time).");
            attachments.Add(attachment);
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        PlayerMail mail = new()
        {
            Id = $"dbtool-{Guid.NewGuid():N}",
            Status = 0,
            SendName = sender,
            Title = title,
            Content = content,
            CreateTime = now,
            SendTime = now,
            ExpireTime = expireDays == 0 ? 0 : now + expireDays * 86400L,
            RewardGoodsList = attachments.Count == 0 ? null : attachments,
        };
        ChangePlayer(uid, $"player {uid}: mail \"{title}\" sent", update: id => new BsonDocument("$push",
            new BsonDocument("mails", mail.ToBsonDocument())));
        return mail.Id;
    }

    public static void DeleteMail(long uid, string mailId)
    {
        MailView mail = Mails(uid).FirstOrDefault(entry => entry.Id == mailId)
            ?? throw new EditRejected("not-owned", "That mail is no longer there.");
        if (mail.Protected)
            throw new EditRejected("mail-protected", "This notice comes back at every login and cannot be deleted.");
        ChangePlayer(uid, $"player {uid}: mail \"{mail.Title}\" deleted", update: id => new BsonDocument("$pull",
            new BsonDocument("mails", new BsonDocument("$or", new BsonArray
            {
                // The driver stores PlayerMail.Id as the nested id ("_id"); hand-made entries may say "id".
                new BsonDocument("_id", mailId), new BsonDocument("id", mailId),
            }))));
    }

    private static FilterDefinition<BsonDocument> PlayerFilter(long uid) =>
        Builders<BsonDocument>.Filter.Or(
            Builders<BsonDocument>.Filter.Eq("player_data._id", uid),
            Builders<BsonDocument>.Filter.Eq("player_data.Id", uid));

    private static BsonDocument PlayerDocument(long uid) =>
        AscNet.Common.Common.db.GetCollection<BsonDocument>("players").Find(PlayerFilter(uid)).FirstOrDefault()
            ?? throw new EditRejected("no-player", $"There is no player {uid}.");

    private static void ChangePlayer(long uid, string note, Func<ObjectId, BsonDocument> update)
    {
        lock (Session.GetPlayerOperationLock(uid))
        {
            ObjectId id = PlayerDocument(uid)["_id"].AsObjectId;
            PlayerEditor.JournalDocuments(note, [("players", id)], () =>
                AscNet.Common.Common.db.GetCollection<BsonDocument>("players").UpdateOne(new BsonDocument("_id", id), update(id)));
        }
    }

    // ---- cosmetics ----

    public static readonly string[] CosmeticKinds = ["medal", "nameplate", "emoji", "title", "chatboard", "portrait", "furniture", "fashion"];

    public sealed record CosmeticOutcome(int Granted, int Total, int Already, int Skipped, int Documents);

    /// <summary>
    /// What the tool can unlock of one kind, with names where the game's tables have them. Outfits are listed by the
    /// player page's own catalog.
    /// </summary>
    public static IReadOnlyList<CatalogEntry> CosmeticCatalog(string kind) => CosmeticCatalogs.Value.TryGetValue(kind, out var list)
        ? list
        : throw new EditRejected("bad-kind", $"'{kind}' is not one of {string.Join(", ", CosmeticKinds)}.");

    private static readonly Lazy<Dictionary<string, IReadOnlyList<CatalogEntry>>> CosmeticCatalogs = new(() =>
    {
        static string Text(string? name, int id) => string.IsNullOrWhiteSpace(name) ? "#" + id : name.Trim();
        return new Dictionary<string, IReadOnlyList<CatalogEntry>>
        {
            ["medal"] = TableReaderV2.Parse<MedalTable>().OrderBy(row => row.Id)
                .Select(row => new CatalogEntry(row.Id, Text(row.Name, row.Id), null, 0, 0, 0, 0, false)).ToList(),
            ["nameplate"] = TableReaderV2.Parse<NameplateTable>().Where(row => Character.IsGrantableNameplate(row)).OrderBy(row => row.Id)
                .Select(row => new CatalogEntry(row.Id, "#" + row.Id, null,
                    row.Group, row.NameplateQuality, 0, 0, false)).ToList(),
            ["emoji"] = TableReaderV2.Parse<EmojiTable>().OrderBy(row => row.Id)
                .Select(row => new CatalogEntry(row.Id, Text(row.Name, row.Id), null, 0, 0, 0, 0, false)).ToList(),
            ["title"] = TableReaderV2.Parse<ScoreTitleTable>().OrderBy(row => row.Id)
                .Select(row => new CatalogEntry(row.Id, "#" + row.Id, null, row.Type, row.InitQuality, 0, 0, false)).ToList(),
            ["chatboard"] = TableReaderV2.Parse<ChatBoardTable>().OrderBy(row => row.Id)
                .Select(row => new CatalogEntry(row.Id, "#" + row.Id, null, 0, 0, 0, 0, false)).ToList(),
            ["portrait"] = TableReaderV2.Parse<HeadPortraitTable>().Where(row => Convert.ToInt32(row.Expire) == 0).OrderBy(row => row.Id)
                .Select(row => new CatalogEntry(row.Id, Text(row.Name, row.Id), null, row.Type, Convert.ToInt32(row.Quality), 0, 0, false)).ToList(),
            ["furniture"] = TableReaderV2.Parse<FurnitureTable>().Where(row => Cosmetics.IsGrantableFurniture(row.Id)).OrderBy(row => row.Id)
                .Select(row => new CatalogEntry(row.Id, Text(row.Name, row.Id), null, row.TypeId, row.Quality, 0, 0, false)).ToList(),
        };
    });

    /// <summary>
    /// Unlocks one entry of a kind, or every entry (<paramref name="id"/> null), with the same rules as the in-game
    /// <c>/unlock</c> command; furniture takes a count, outfits unlock as a reward does (with their portrait).
    /// </summary>
    public static CosmeticOutcome Unlock(long uid, string kind, int? id, int count)
    {
        if (!CosmeticKinds.Contains(kind))
            throw new EditRejected("bad-kind", $"'{kind}' is not one of {string.Join(", ", CosmeticKinds)}.");
        if (kind == "furniture" && id is null)
            throw new EditRejected("bad-kind", "Furniture is added one kind at a time.");
        bool all = id is null;
        int target = id ?? 0;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        CosmeticOutcome? result = null;
        string note = $"player {uid}: unlock {kind} {(all ? "all" : target.ToString(System.Globalization.CultureInfo.InvariantCulture))}"
            + (kind == "furniture" ? $" ×{count}" : "");
        OfflinePlayerBuild.Outcome outcome = OfflinePlayerBuild.Run(uid, note, session =>
        {
            try
            {
                SaveChanged(session, () => result = UnlockOn(session, kind, all, target, count, now));
            }
            catch (CosmeticsException ex)
            {
                throw new EditRejected("not-allowed", ex.Message);
            }
            return result!.Granted;
        });
        return result! with { Documents = outcome.Documents };
    }

    internal static CosmeticOutcome UnlockOn(Session session, string kind, bool all, int id, int count, long now)
    {
        switch (kind)
        {
            case "medal":
                Cosmetics.MedalResult medals = Cosmetics.Medals(session, all, id, now);
                return new CosmeticOutcome(medals.Changed.Count, medals.Total, medals.Already, 0, 0);
            case "furniture":
                Cosmetics.FurnitureResult furniture = Cosmetics.Furniture(session, id, count);
                return new CosmeticOutcome(furniture.Count, 1, 0, 0, 0);
            case "fashion":
                return UnlockFashions(session, all, id);
        }
        Cosmetics.Plan plan = kind switch
        {
            "nameplate" => Cosmetics.Nameplates(session, all, id, now),
            "emoji" => Cosmetics.Emojis(session, all, id, now),
            "title" => Cosmetics.Titles(session, all, id),
            "chatboard" => Cosmetics.ChatBoards(session, all, id, now),
            _ => Cosmetics.Portraits(session, all, id, now),
        };
        Cosmetics.GrantResult grant = Cosmetics.Grant(session, plan);
        return new CosmeticOutcome(grant.Granted + plan.Refreshed, plan.Total, plan.Already, plan.Unsupported + grant.Rejected, 0);
    }

    private static CosmeticOutcome UnlockFashions(Session session, bool all, int id)
    {
        List<FashionTable> rows = TableReaderV2.Parse<FashionTable>().GroupBy(row => row.Id).Select(group => group.First())
            .Where(row => all ? Character.IsOwnableCharacter((uint)row.CharacterId) : row.Id == id).ToList();
        if (rows.Count == 0)
            throw new CosmeticsException(all ? "The client has no outfits." : $"Unknown outfit id {id}.");
        int granted = 0, already = 0;
        List<HeadPortraitList> heads = [];
        foreach (FashionTable row in rows)
        {
            if (session.character.Fashions.Any(fashion => fashion.Id == row.Id))
            {
                already++;
                continue;
            }
            if (RewardHandler.UnlockFashionReward(row.Id, session, null, heads))
                granted++;
        }
        return new CosmeticOutcome(granted, rows.Count, already, rows.Count - granted - already, 0);
    }

    /// <summary>
    /// Takes one entry away. Refused for what the player is using now (worn outfit, current portrait, frame, medal, nameplate
    /// or chat board) and for a character's default outfit; furniture removes one stored, unlocked copy.
    /// </summary>
    public static void RemoveCosmetic(long uid, string kind, int id)
    {
        if (!CosmeticKinds.Contains(kind))
            throw new EditRejected("bad-kind", $"'{kind}' is not one of {string.Join(", ", CosmeticKinds)}.");
        OfflinePlayerBuild.Run(uid, $"player {uid}: remove {kind} {id}", session =>
        {
            SaveChanged(session, () => RemoveOn(session, kind, id));
            return 1;
        });
    }

    private static readonly Lazy<HashSet<long>> DefaultFashions = new(() =>
        TableReaderV2.Parse<CharacterTable>().Where(row => row.DefaultNpcFashtionId > 0).Select(row => (long)row.DefaultNpcFashtionId).ToHashSet());

    private static void RemoveOn(Session session, string kind, int id)
    {
        Player player = session.player;
        Character character = session.character;
        static EditRejected InUse() => new("in-use", "The player is using it now; change it in the game first.");
        int removed;
        switch (kind)
        {
            case "medal":
                if (player.PlayerData.CurrMedalId == id) throw InUse();
                removed = player.UnlockedMedals.RemoveAll(medal => medal.Id == id);
                break;
            case "nameplate":
                if (character.CurrentWearNameplate == id) throw InUse();
                removed = character.Nameplates.RemoveAll(nameplate => nameplate.Id == id);
                break;
            case "emoji":
                removed = character.ChatEmojis.RemoveAll(emoji => emoji.Id == id);
                break;
            case "title":
                removed = character.ScoreTitles?.RemoveAll(title => title.Id == (uint)id) ?? 0;
                break;
            case "chatboard":
                if (player.PlayerData.CurrentChatBoardId == id) throw InUse();
                removed = player.UnlockedChatBoards?.RemoveAll(board => board.Id == id) ?? 0;
                break;
            case "portrait":
                if (player.PlayerData.CurrHeadPortraitId == id || player.PlayerData.CurrHeadFrameId == id) throw InUse();
                removed = player.HeadPortraits.RemoveAll(head => head.Id == id);
                break;
            case "furniture":
                List<PlayerDormFurniture> copies = player.Dorm.Furniture.Where(item => item.ConfigId == (uint)id).ToList();
                PlayerDormFurniture? stored = copies.FirstOrDefault(item => item.DormitoryId <= 0 && !item.IsLocked);
                if (copies.Count > 0 && stored is null)
                    throw new EditRejected("in-use", "Every copy is placed in a room or locked; take one back to storage in the game first.");
                removed = stored is not null && player.Dorm.Furniture.Remove(stored) ? 1 : 0;
                break;
            default:
                if (character.Characters.Any(row => row.FashionId == id || row.CharacterHeadInfo?.HeadFashionId == id)) throw InUse();
                if (DefaultFashions.Value.Contains(id))
                    throw new EditRejected("default-outfit", "A character's default outfit cannot be taken away.");
                removed = character.Fashions.RemoveAll(fashion => fashion.Id == id);
                break;
        }
        if (removed == 0)
            throw new EditRejected("not-owned", $"The player does not have {kind} {id}.");
    }

    public sealed record OwnedCosmetic(int Id, long EndTime, int Count, int Placed, bool InUse);

    /// <summary>What the player owns of each kind (outfits included), and which entries are in use.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<OwnedCosmetic>> OwnedCosmetics(long uid)
    {
        Player player = Player.TryFromPlayerId(uid) ?? throw new EditRejected("no-player", $"There is no player {uid}.");
        Character? character = Character.collection.Find(Builders<Character>.Filter.Eq(x => x.Uid, uid)).FirstOrDefault();
        PlayerData data = player.PlayerData;
        Dictionary<string, IReadOnlyList<OwnedCosmetic>> owned = new()
        {
            ["medal"] = player.UnlockedMedals.Select(medal => new OwnedCosmetic(medal.Id,
                medal.KeepTime == 0 ? 0 : medal.Time + medal.KeepTime, 1, 0, data.CurrMedalId == medal.Id)).ToList(),
            ["chatboard"] = (player.UnlockedChatBoards ?? []).Select(board => new OwnedCosmetic((int)board.Id, board.EndTime, 1, 0,
                data.CurrentChatBoardId == board.Id)).ToList(),
            ["portrait"] = (player.HeadPortraits ?? []).Select(head => new OwnedCosmetic((int)head.Id, 0, 1, 0,
                data.CurrHeadPortraitId == head.Id || data.CurrHeadFrameId == head.Id)).ToList(),
            ["furniture"] = player.Dorm.Furniture.GroupBy(item => item.ConfigId).Select(group => new OwnedCosmetic((int)group.Key, 0,
                group.Count(), group.Count(item => item.DormitoryId > 0), false)).ToList(),
            ["nameplate"] = character is null ? [] : character.Nameplates.Select(nameplate => new OwnedCosmetic(nameplate.Id,
                nameplate.EndTime, 1, 0, character.CurrentWearNameplate == nameplate.Id)).ToList(),
            ["emoji"] = character is null ? [] : character.ChatEmojis.Select(emoji => new OwnedCosmetic(emoji.Id, emoji.EndTime, 1, 0, false)).ToList(),
            ["title"] = character?.ScoreTitles is null ? [] : character.ScoreTitles.Select(title => new OwnedCosmetic((int)title.Id, 0,
                title.Score, title.Quality, false)).ToList(),
            ["fashion"] = character?.Fashions is null ? [] : character.Fashions.Select(fashion => new OwnedCosmetic((int)fashion.Id, 0, 1, 0,
                character.Characters.Any(row => row.FashionId == fashion.Id || row.CharacterHeadInfo?.HeadFashionId == fashion.Id))).ToList(),
        };
        return owned;
    }
}
