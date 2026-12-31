using System.Text.Json.Nodes;
using AscNet.Common.Database.Transfer;
using AscNet.GameServer.Game;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>
    /// The equipment screens (every weapon and memory with filters and bulk steps, one piece with hypertune slots, set
    /// bonuses, overrun suits and the lock), a CUB's worn skills, and the kind and values of history notes and refusal details
    /// so the page can say them in the player's language.
    /// </summary>
    public partial class DbToolController
    {
        private static void RegisterGearApi(WebApplication app)
        {
            Api(app, "GET", "/gear", async (ctx) => await WriteJson(ctx, new { ok = true, gear = GearEditor.List(QueryUid(ctx)) }));
            Api(app, "GET", "/gear/detail", async (ctx) =>
                await WriteJson(ctx, new { ok = true, gear = GearEditor.Detail(QueryUid(ctx), QueryId(ctx, "equipId")) }));
            Api(app, "POST", "/gear/lock", (ctx) => PlayerWrite(ctx, body =>
                GearEditor.SetLock(Uid(body), Ids(body), OptionalBool(body, "locked") ?? throw Missing("locked"))));
            Api(app, "POST", "/gear/max", (ctx) => PlayerWrite(ctx, body => GearEditor.MaxSome(Uid(body), Ids(body))));
            Api(app, "POST", "/gear/remove", (ctx) => PlayerWrite(ctx, body => GearEditor.RemoveSome(Uid(body), Ids(body))));
            Api(app, "POST", "/gear/dismantle", (ctx) => PlayerWrite(ctx, body => GearEditor.Dismantle(Uid(body), Ids(body))));
            Api(app, "POST", "/gear/hypertune", (ctx) => PlayerWrite(ctx, body =>
                GearEditor.SetHypertune(Uid(body), Id(body, "equipId"), RequiredInt(body, "slot"), OptionalBool(body, "on") ?? throw Missing("on"))));
            Api(app, "POST", "/gear/suit/remove", (ctx) => PlayerWrite(ctx, body =>
                GearEditor.RemoveOverrunSuit(Uid(body), Id(body, "equipId"), RequiredInt(body, "suitId"))));

            Api(app, "GET", "/partner/skills", async (ctx) =>
                await WriteJson(ctx, new { ok = true, skills = GearEditor.PartnerSkills(QueryUid(ctx), (int)QueryId(ctx, "partnerId")) }));
            Api(app, "POST", "/partner/main", (ctx) => PlayerWrite(ctx, body =>
                GearEditor.SetPartnerMainSkill(Uid(body), RequiredInt(body, "partnerId"), RequiredInt(body, "skillId"))));
            Api(app, "POST", "/partner/support", (ctx) => PlayerWrite(ctx, body =>
                GearEditor.SetPartnerSupportSkills(Uid(body), RequiredInt(body, "partnerId"), Ints(body, "skills"))));
            Api(app, "POST", "/partner/lock", (ctx) => PlayerWrite(ctx, body =>
                GearEditor.SetPartnerLock(Uid(body), RequiredInt(body, "partnerId"), OptionalBool(body, "locked") ?? throw Missing("locked"))));
        }

        private static List<uint> Ids(JsonObject body) =>
            Ints(body, "ids").Select(id => id > 0 ? (uint)id : throw new EditRejected("bad-number", "'ids' must be positive ids.")).ToList();

        private static List<int> Ints(JsonObject body, string name)
        {
            if (body[name] is not JsonArray array)
                throw Missing(name);
            if (array.Count > GearEditor.MaxBatch)
                throw new EditRejected("too-many", $"At most {GearEditor.MaxBatch} at once.");
            List<int> values = new(array.Count);
            foreach (JsonNode? node in array)
            {
                if (node is JsonValue value && value.TryGetValue(out int number))
                    values.Add(number);
                else if (node is JsonValue real && real.TryGetValue(out double d) && Math.Floor(d) == d && d is >= int.MinValue and <= int.MaxValue)
                    values.Add((int)d);
                else
                    throw new EditRejected("bad-number", $"'{name}' must hold whole numbers.");
            }
            return values;
        }

        // ---- the kind and values of notes and refusals, with names where an id names something in the tables ----

        private static JsonObject? NoteDetail(BsonDocument entry)
        {
            ToolTextInfo? info = entry.GetValue("note_kind", BsonNull.Value) is { IsString: true } kind
                && entry.GetValue("note_args", BsonNull.Value) is { IsBsonDocument: true } args
                ? new ToolTextInfo(kind.AsString, args.AsBsonDocument.Elements.ToDictionary(e => e.Name, e => e.Value.ToString() ?? ""))
                : ToolText.Note(entry.GetValue("note", BsonNull.Value) is { IsString: true } note ? note.AsString : null);
            return info is null ? null : TextJson(info);
        }

        /// <summary>A player's name for a history note about them (a friend, a request); null when there is none.</summary>
        private static string? PlayerName(long uid)
        {
            BsonDocument? doc = Common.Common.db.GetCollection<BsonDocument>("players")
                .Find(new BsonDocument("$or", new BsonArray { new BsonDocument("player_data._id", uid), new BsonDocument("player_data.Id", uid) }))
                .Project(new BsonDocument("player_data.Name", 1)).FirstOrDefault();
            return doc is not null && doc.TryGetValue("player_data", out BsonValue data) && data.IsBsonDocument
                && data.AsBsonDocument.TryGetValue("Name", out BsonValue name) && name.IsString && name.AsString.Length > 0 ? name.AsString : null;
        }

        private static JsonObject? ErrorDetail(string? message) => ToolText.Error(message) is { } info ? TextJson(info) : null;

        private static JsonObject TextJson(ToolTextInfo info)
        {
            JsonObject args = new();
            foreach ((string key, string value) in info.Args)
                args[key] = value;
            JsonObject names = new();
            foreach ((string key, string value) in info.Args)
            {
                if (!int.TryParse(value, out int id) || id <= 0)
                    continue;
                string? other = key switch
                {
                    "task" => OfflinePlayerRest.MissionName(id),
                    "room" => OfflinePlayerRest.RoomName(id),
                    "player" => PlayerName(id),
                    "relinkItem" => OfflineRelink.ItemName(id),
                    "relinkEquip" => OfflineRelink.EquipName(id),
                    "relinkStage" => OfflineRelink.StageName(id),
                    _ => null,
                };
                if (other is not null)
                {
                    names[key] = other;
                    continue;
                }
                string? kind = key switch
                {
                    "character" => "character",
                    "item" => "item",
                    "fashion" => "fashion",
                    "equipTemplate" => "equip",
                    _ => null,
                };
                if (kind is null)
                    continue;
                CatalogEntry? entry = PlayerEditor.Catalog(kind).FirstOrDefault(x => x.Id == id);
                if (entry is not null)
                    names[key] = string.IsNullOrWhiteSpace(entry.Detail) || kind != "character" ? entry.Name : $"{entry.Name} · {entry.Detail}";
            }
            return new JsonObject { ["kind"] = info.Kind, ["args"] = args, ["names"] = names };
        }
    }
}
