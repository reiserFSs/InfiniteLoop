using System.Text.Json.Nodes;
using AscNet.Common.Database.Transfer;
using AscNet.GameServer.Game;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>The character screen: skills, awakening, worn gear (resonance, overrun), outfits and CUBs.</summary>
    public partial class DbToolController
    {
        private static void RegisterCharacterApi(WebApplication app)
        {
            Api(app, "GET", "/character", async (ctx) =>
                await WriteJson(ctx, new { ok = true, character = CharacterEditor.Read(QueryUid(ctx), QueryId(ctx, "id")) }));
            Api(app, "GET", "/character/gear/candidates", async (ctx) =>
                await WriteJson(ctx, new { ok = true, items = CharacterEditor.Candidates(QueryUid(ctx), QueryId(ctx, "id"), (int)QueryId(ctx, "site", allowZero: true)) }));
            Api(app, "GET", "/equip/resonance", async (ctx) =>
                await WriteJson(ctx, new { ok = true, items = CharacterEditor.ResonanceChoices(QueryUid(ctx), QueryId(ctx, "equipId"), (int)QueryId(ctx, "slot")) }));
            Api(app, "GET", "/equip/suits", async (ctx) => await WriteJson(ctx, new { ok = true, items = CharacterEditor.OverrunSuits() }));
            Api(app, "GET", "/partners", async (ctx) => await WriteJson(ctx, new { ok = true, items = CharacterEditor.Partners(QueryUid(ctx)) }));
            Api(app, "GET", "/partners/catalog", async (ctx) => await WriteJson(ctx, new { ok = true, items = CharacterEditor.PartnerCatalog() }));

            Api(app, "POST", "/character/skill", (ctx) => PlayerWrite(ctx, body =>
                CharacterEditor.SetSkillLevel(Uid(body), Id(body, "id"), RequiredInt(body, "skillId"), RequiredInt(body, "level"))));
            Api(app, "POST", "/character/skill/switch", (ctx) => PlayerWrite(ctx, body =>
                CharacterEditor.SwitchSkill(Uid(body), Id(body, "id"), RequiredInt(body, "skillId"))));
            Api(app, "POST", "/character/skill/unlock", (ctx) => PlayerWrite(ctx, body => CharacterEditor.UnlockSkills(Uid(body), Id(body, "id"))));
            Api(app, "POST", "/character/skill/max", (ctx) => PlayerWrite(ctx, body => CharacterEditor.MaxSkills(Uid(body), Id(body, "id"))));
            Api(app, "POST", "/character/awaken", (ctx) => PlayerWrite(ctx, body =>
                CharacterEditor.SetAwaken(Uid(body), Id(body, "id"), RequiredInt(body, "groupId"), RequiredInt(body, "level"))));
            Api(app, "POST", "/character/awaken/switch", (ctx) => PlayerWrite(ctx, body =>
                CharacterEditor.SwitchAwaken(Uid(body), Id(body, "id"), RequiredInt(body, "skillId"))));
            Api(app, "POST", "/character/awaken/max", (ctx) => PlayerWrite(ctx, body => CharacterEditor.MaxAwaken(Uid(body), Id(body, "id"))));
            Api(app, "POST", "/character/gear", (ctx) => PlayerWrite(ctx, body =>
                CharacterEditor.PutOn(Uid(body), Id(body, "id"), Id(body, "equipId"))));
            Api(app, "POST", "/character/gear/off", (ctx) => PlayerWrite(ctx, body => CharacterEditor.TakeOff(Uid(body), Id(body, "equipId"))));
            Api(app, "POST", "/character/fashion", (ctx) => PlayerWrite(ctx, body =>
                CharacterEditor.UseFashion(Uid(body), Id(body, "id"), RequiredInt(body, "fashionId"))));
            Api(app, "POST", "/character/weaponfashion", (ctx) => PlayerWrite(ctx, body =>
                CharacterEditor.UseWeaponFashion(Uid(body), Id(body, "id"), RequiredInt(body, "weaponFashionId"))));

            Api(app, "POST", "/equip/progress", (ctx) => PlayerWrite(ctx, body =>
                CharacterEditor.SetEquipProgress(Uid(body), Id(body, "equipId"), OptionalInt(body, "breakthrough"), OptionalInt(body, "level"))));
            Api(app, "POST", "/equip/resonance", (ctx) => PlayerWrite(ctx, body =>
                CharacterEditor.SetResonance(Uid(body), Id(body, "equipId"), RequiredInt(body, "slot"),
                    OptionalString(body, "kind") ?? throw Missing("kind"), OptionalInt(body, "resonanceId") ?? 0)));
            Api(app, "POST", "/equip/overrun", (ctx) => PlayerWrite(ctx, body =>
                CharacterEditor.SetOverrun(Uid(body), Id(body, "equipId"), RequiredInt(body, "level"))));
            Api(app, "POST", "/equip/overrun/suit", (ctx) => PlayerWrite(ctx, body =>
                CharacterEditor.ChooseOverrunSuit(Uid(body), Id(body, "equipId"), RequiredInt(body, "suitId"))));

            Api(app, "POST", "/partner", (ctx) => PlayerWrite(ctx, body => CharacterEditor.AddPartner(Uid(body), RequiredInt(body, "templateId"))));
            Api(app, "POST", "/partner/remove", (ctx) => PlayerWrite(ctx, body => CharacterEditor.RemovePartner(Uid(body), RequiredInt(body, "partnerId"))));
            Api(app, "POST", "/partner/set", (ctx) => PlayerWrite(ctx, body =>
                CharacterEditor.SetPartner(Uid(body), RequiredInt(body, "partnerId"), OptionalInt(body, "level"), OptionalInt(body, "breakthrough"),
                    OptionalInt(body, "quality"))));
            Api(app, "POST", "/partner/skill", (ctx) => PlayerWrite(ctx, body =>
                CharacterEditor.SetPartnerSkill(Uid(body), RequiredInt(body, "partnerId"), RequiredInt(body, "skillId"), RequiredInt(body, "level"))));
            Api(app, "POST", "/partner/max", (ctx) => PlayerWrite(ctx, body => CharacterEditor.MaxPartner(Uid(body), RequiredInt(body, "partnerId"))));
            Api(app, "POST", "/partner/carry", (ctx) => PlayerWrite(ctx, body =>
                CharacterEditor.CarryPartner(Uid(body), RequiredInt(body, "partnerId"), (uint)(OptionalInt(body, "id") ?? 0))));
        }

        private static uint Id(JsonObject body, string name) => OptionalId(body, name) ?? throw Missing(name);

        private static uint QueryId(HttpContext ctx, string name, bool allowZero = false) =>
            uint.TryParse(RequiredQuery(ctx, name), out uint id) && (allowZero || id > 0)
                ? id
                : throw new EditRejected("bad-number", $"'{name}' must be a positive id.");
    }
}
