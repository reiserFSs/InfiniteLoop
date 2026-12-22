using System.Text;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.attrib;
using AscNet.Table.V2.share.character.skill;
using AscNet.Table.V2.share.equip;

namespace AscNet.GameServer.Commands
{
    // list / inspect / level / breakthrough / resonance / overrun: every bound comes from the tables the
    // client reads (EquipBreakThrough, EquipResonance, AttribPool, CharacterSkillPool, WeaponSkillPool,
    // WeaponOverrun) and skill bonuses are kept under the client's CharacterSkillLevelEffect cap.
    internal partial class EquipCommand
    {
        private const int ListLimit = 30;

        private static void Reject(string reason) => throw new CommandMessageCallbackException($"Rejected: {reason}");

        private static string NameOf(EquipData equip) =>
            Character.ResolveEquipTemplate(equip.TemplateId)?.Name ?? $"template {equip.TemplateId}";

        private static string Describe(EquipData equip) =>
            $"#{equip.Id} {NameOf(equip)} (template {equip.TemplateId}) Lv{equip.Level} BT{equip.Breakthrough}" +
            (equip.CharacterId > 0 ? $" worn by {equip.CharacterId}" : " unworn");

        private EquipData SingleTarget()
        {
            if (!uint.TryParse(Target, out uint id))
                Reject("give the equip record id (see /equip list).");
            if (session.character.Equips.Find(equip => equip.Id == id) is EquipData byRecord)
                return byRecord;
            // Players often type the weapon's id from the game data: that is the template, not the record.
            List<EquipData> copies = session.character.Equips.Where(equip => equip.TemplateId == id).ToList();
            if (copies.Count == 1)
                return copies[0];
            if (copies.Count > 1)
                Reject($"you own {copies.Count} copies of {NameOf(copies[0])} (template {id}); give one record id: "
                    + string.Join(", ", copies.Select(equip => $"#{equip.Id} Lv{equip.Level}" + (equip.CharacterId > 0 ? $" worn by {equip.CharacterId}" : ""))) + ".");
            throw new CommandMessageCallbackException(Character.ResolveEquipTemplate(id) is EquipTable row
                ? $"Rejected: you don't own {row.Name} (template {id})."
                : $"Rejected: no equip with record id {id}. Use /equip list.");
        }

        private List<EquipData> Targets()
        {
            List<EquipData> equips;
            if (Target.Equals("all", StringComparison.OrdinalIgnoreCase))
                equips = session.character.Equips.Where(equip => equip.CharacterId > 0).ToList();
            else if (Target.Length > 1 && char.ToLowerInvariant(Target[0]) == 'c')
            {
                uint characterId = uint.Parse(Target[1..]);
                if (!session.character.Characters.Any(character => character.Id == characterId))
                    Reject($"character {characterId} is not owned.");
                equips = session.character.Equips.Where(equip => equip.CharacterId == (int)characterId).ToList();
            }
            else
                equips = [SingleTarget()];
            if (equips.Count == 0)
                Reject("no matching equip is worn.");
            return equips;
        }

        private void SaveAndPush(IEnumerable<EquipData> changed)
        {
            NotifyEquipDataList notify = new();
            notify.EquipDataList.AddRange(changed);
            session.character.SaveChecked();
            session.SendPush(notify);
        }

        private void List()
        {
            IEnumerable<EquipData> equips = session.character.Equips;
            string filter = Target.ToLowerInvariant();
            if (filter is "weapons" or "memories")
                equips = equips.Where(equip => (Character.ResolveEquipTemplate(equip.TemplateId)?.Site ?? 0) == 0 == (filter == "weapons"));
            else if (filter.Length > 1 && filter[0] == 'c')
                equips = equips.Where(equip => equip.CharacterId == int.Parse(filter[1..]));
            else if (filter.Length > 0 && filter != "all")
                Reject("list takes weapons, memories, all or c<characterId>; use /equip inspect <recordId> for one equip.");

            List<EquipData> rows = equips.OrderBy(equip => equip.Id).ToList();
            StringBuilder text = new($"{rows.Count} equip(s):");
            foreach (EquipData equip in rows.Take(ListLimit))
                text.Append('\n').Append(Describe(equip));
            if (rows.Count > ListLimit)
                text.Append($"\n... {rows.Count - ListLimit} more, narrow with weapons|memories|c<characterId>.");
            throw new CommandMessageCallbackException(text.ToString());
        }

        private static int MaxBreakthrough(uint templateId) => PlayerBuild.MaxBreakthrough(templateId);

        private static int MaxOverrunLevel(uint templateId, int characterId) => PlayerBuild.MaxOverrunLevel(templateId, characterId);

        private void Inspect()
        {
            EquipData equip = SingleTarget();
            EquipTable? row = Character.ResolveEquipTemplate(equip.TemplateId);
            EquipBreakThroughTable? step = Character.ResolveEquipBreakThrough(equip.TemplateId, equip.Breakthrough);
            bool weapon = row is { Site: 0 };
            StringBuilder text = new(Describe(equip));
            text.Append($"\n{(weapon ? "Weapon" : $"Memory site {row?.Site}")}, {row?.Star}-star");
            text.Append($"\nLevel {equip.Level}/{step?.LevelLimit}, breakthrough {equip.Breakthrough}/{MaxBreakthrough(equip.TemplateId)}");

            EquipResonanceTable? resonance = TableReaderV2.Parse<EquipResonanceTable>().Find(r => r.Id == equip.TemplateId);
            int slots = weapon ? 3 : 2;
            for (int slot = 1; slot <= slots; slot++)
            {
                int attribPool = resonance?.AttribPoolId.ElementAtOrDefault(slot - 1) ?? 0;
                int skillPool = resonance?.CharacterSkillPoolId.ElementAtOrDefault(slot - 1) ?? 0;
                int weaponPool = resonance?.WeaponSkillPoolId.ElementAtOrDefault(slot - 1) ?? 0;
                if (attribPool + skillPool + weaponPool <= 0)
                    continue;
                ResonanceInfo? current = equip.ResonanceInfo.Find(info => info.Slot == slot);
                text.Append($"\nResonance slot {slot}: ")
                    .Append(current is null ? "empty" : $"{current.Type} {current.TemplateId} (character {current.CharacterId})")
                    .Append($" [pools: attrib {attribPool}, character skill {skillPool}, weapon skill {weaponPool}]");
            }
            if (weapon)
                text.Append($"\nOverrun level {equip.WeaponOverrunData.Level}/{MaxOverrunLevel(equip.TemplateId, equip.CharacterId)}, " +
                    $"active suits [{string.Join(",", equip.WeaponOverrunData.ActiveSuits)}], chosen suit {equip.WeaponOverrunData.ChoseSuit}");
            throw new CommandMessageCallbackException(text.ToString());
        }

        private int ParseValue(string what)
        {
            if (Value.Length == 0)
                Reject($"give {what} (a number or max).");
            return Value.Equals("max", StringComparison.OrdinalIgnoreCase) ? int.MaxValue
                : int.TryParse(Value, out int number) ? number : throw new CommandMessageCallbackException($"Rejected: {what} is out of range.");
        }

        private void Max()
        {
            List<EquipData> equips = Targets();
            List<PlayerBuild.EquipMaxStep> plan;
            List<CharacterData> clampedCharacters;
            try
            {
                plan = PlayerBuild.MaxEquips(session, equips, out clampedCharacters);
            }
            catch (PlayerBuildException ex)
            {
                throw new CommandMessageCallbackException(ex.Message);
            }

            SaveAndPush(equips);
            if (clampedCharacters.Count > 0)
                session.SendPush(new NotifyCharacterDataList { CharacterDataList = clampedCharacters });
            throw new CommandMessageCallbackException($"Maxed {equips.Count} equip(s): {string.Join(", ", plan.Select(p => $"#{p.Equip.Id}=BT{p.Step.Times} Lv{p.Step.LevelLimit}" + (p.OverrunLevel > 0 ? $" OR{p.Equip.WeaponOverrunData.Level}" : "")))}.");
        }

        private void Level()
        {
            int wanted = ParseValue("a level");
            List<EquipData> equips = Targets();
            List<(EquipData Equip, int Breakthrough, int Level)> plan = [];
            foreach (EquipData equip in equips)
            {
                (int bt, int level) = Shared(() => EquipBuild.PlanLevel(equip, wanted));
                plan.Add((equip, bt, level));
            }
            foreach ((EquipData equip, int bt, int level) in plan)
                EquipBuild.ApplyLevel(equip, bt, level);
            SaveAndPush(equips);
            throw new CommandMessageCallbackException($"Set level on {equips.Count} equip(s): {string.Join(", ", plan.Select(p => $"#{p.Equip.Id}=BT{p.Breakthrough} Lv{p.Level}"))}.");
        }

        // The shared steps refuse with the command's own "Rejected: …" text.
        private static T Shared<T>(Func<T> step)
        {
            try
            {
                return step();
            }
            catch (PlayerBuildException ex)
            {
                throw new CommandMessageCallbackException(ex.Message);
            }
        }

        private static void Shared(Action step) => Shared(() => { step(); return 0; });

        private void Breakthrough()
        {
            int wanted = ParseValue("a breakthrough step");
            List<EquipData> equips = Targets();
            List<(EquipData Equip, EquipBreakThroughTable Step)> plan = [];
            foreach (EquipData equip in equips)
                plan.Add((equip, Shared(() => EquipBuild.PlanBreakthrough(equip, wanted))));
            foreach ((EquipData equip, EquipBreakThroughTable step) in plan)
                EquipBuild.ApplyBreakthrough(equip, step);
            SaveAndPush(equips);
            throw new CommandMessageCallbackException($"Set breakthrough on {equips.Count} equip(s): {string.Join(", ", plan.Select(p => $"#{p.Equip.Id}=BT{p.Step.Times} (Lv{p.Equip.Level}/{p.Step.LevelLimit})"))}.");
        }

        private void Resonance()
        {
            EquipData equip = SingleTarget();
            int slot = int.TryParse(Value, out int parsedSlot) ? parsedSlot : 0;
            string kind = Option.ToLowerInvariant();
            int id = kind != "clear" && int.TryParse(ResonanceId, out int parsedId) ? parsedId : 0;
            int? bound = BoundCharacter.Length > 0 ? int.Parse(BoundCharacter) : null;
            Shared(() => EquipBuild.SetResonance(session, equip, slot, kind, id, bound));
            SaveAndPush([equip]);
            throw new CommandMessageCallbackException(kind == "clear"
                ? $"Cleared resonance slot {slot} on #{equip.Id}."
                : $"Set resonance slot {slot} on #{equip.Id} to {kind} {ResonanceId}.");
        }

        private void Overrun()
        {
            EquipData equip = SingleTarget();
            Shared(() => EquipBuild.RequireWeapon(equip));

            if (Value.Equals("suit", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(Option, out int suitId))
                    Reject("use: overrun <recordId> suit <suitId>.");
                Shared(() => EquipBuild.ChooseOverrunSuit(equip, suitId));
                SaveAndPush([equip]);
                throw new CommandMessageCallbackException($"Activated and chose overrun suit {suitId} on #{equip.Id}.");
            }

            int level = ParseValue("an overrun level");
            Shared(() => EquipBuild.SetOverrunLevel(session, equip, level));
            SaveAndPush([equip]);
            throw new CommandMessageCallbackException($"Set overrun level {equip.WeaponOverrunData.Level} on #{equip.Id}.");
        }
    }
}
