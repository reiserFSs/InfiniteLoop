using AscNet.Common.Database;
using AscNet.Common.Util;
using AscNet.Common.MsgPack;
using AscNet.GameServer.Game;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.character.enhanceskill;
using AscNet.Table.V2.share.character.grade;
using AscNet.Table.V2.share.character.quality;
using AscNet.Table.V2.share.character.skill;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.exhibition;
using AscNet.Table.V2.share.teamrecommend;
using AscNet.Table.V2.share.trust;

namespace AscNet.GameServer.Commands
{
    [CommandName("character")]
    internal class CharacterCommand : Command
    {
        public CharacterCommand(Session session, string[] args, bool validate = true) : base(session, args, validate) { }

        const string Usage = "Usage: /character add <id|all> | /character max <id|all> [gear] | " +
            "/character set <id> level|grade|quality|star|awaken|trust <value> | /character set <id> skill <skillId> <level>";

        public override string Help =>
            "Command to modify characters. Forms: /character add <id|all> | /character max <id|all> [gear] | " +
            "/character set <id> level|grade|quality|star|awaken|trust <value> | /character set <id> skill <skillId> <level>. " +
            "max raises level, quality, grade, trust, liberation, awakening and every skill to the table maximum " +
            "(skills never above the client battle cap); 'gear' also wears the recommended weapon and memories. " +
            "All values are validated against the game tables.";

        [Argument(0, @"^(add|max|set)$", "The operation selected (add, max, set)", ArgumentFlags.IgnoreCase)]
        string Op { get; set; } = string.Empty;

        [Argument(1, @"^[0-9]+$|^all$", "The target character, value is character id or 'all'", ArgumentFlags.IgnoreCase)]
        string Target { get; set; } = string.Empty;

        [Argument(2, @"^(gear|level|grade|quality|star|awaken|trust|skill)$", "max: 'gear'; set: level, grade, quality, star, awaken, trust or skill", ArgumentFlags.Optional | ArgumentFlags.IgnoreCase)]
        string Field { get; set; } = string.Empty;

        [Argument(3, @"^[0-9]+$", "set: the new value, or the skill id for 'skill'", ArgumentFlags.Optional)]
        string First { get; set; } = string.Empty;

        [Argument(4, @"^[0-9]+$", "set skill: the new base level", ArgumentFlags.Optional)]
        string Second { get; set; } = string.Empty;

        static CommandMessageCallbackException Fail(string message) => new(message);

        public override void Execute()
        {
            try
            {
                Run();
            }
            catch (PlayerBuildException ex)
            {
                throw Fail(ex.Message);
            }
        }

        void Run()
        {
            Target = Target.ToLowerInvariant();
            switch (Op.ToLowerInvariant())
            {
                case "add":
                    if (Field != "" || First != "" || Second != "")
                        throw Fail(Usage);
                    Add();
                    break;
                case "max":
                    if (!Field.Equals("gear", StringComparison.OrdinalIgnoreCase) && Field != "" || First != "" || Second != "")
                        throw Fail(Usage);
                    Max(Field != "");
                    break;
                case "set":
                    Set();
                    break;
                default:
                    throw new InvalidOperationException("Invalid operation!");
            }
        }

        void Add()
        {
            int id = Miscs.ParseIntOr(Target);
            RewardApplicationResult result;
            if (Target == "all")
            {
                result = PlayerBuild.AddMissingCharacters(session);
            }
            else
            {
                result = RewardHandler.ApplyRewards([ new Reward() { Id = id, Type = RewardType.Character } ], session);
            }
            session.inventory.SaveChecked();
            session.character.SaveChecked();
            if (result.DormFurnitureChanged || result.GatherRewardIds.Count > 0 || result.HeadPortraitData.Heads.Count > 0)
                session.player.SaveChecked();
            result.SendPushes(session);
        }

        // ---- table limits (authoritative: Resources/table/share; shared with the database tool) ----

        static CharacterTable Template(CharacterData character) => PlayerBuild.Template(character);
        static int MaxLevel(CharacterData character) => PlayerBuild.MaxLevel(character);
        static List<int> Grades(CharacterData character) => PlayerBuild.Grades(character);
        static List<int> Qualities(CharacterData character) => PlayerBuild.Qualities(character);
        static int MaxStar(CharacterData character, int quality) => PlayerBuild.MaxStar(character, quality);
        static List<int> TrustLevels(CharacterData character) => PlayerBuild.TrustLevels(character);
        int SkillCap(CharacterData character, int skillId) => PlayerBuild.SkillCap(session, character, skillId);

        internal static void MaxProgress(Session session, CharacterData character, List<int> newGatherIds) =>
            PlayerBuild.MaxProgress(session, character, newGatherIds);

        internal static void MaxSkills(Session session, CharacterData character) =>
            PlayerBuild.MaxSkills(session, character);

        // ---- set ----

        void Set()
        {
            if (Target == "all" || Field == "" || Field.Equals("gear", StringComparison.OrdinalIgnoreCase) || First == "")
                throw Fail(Usage);
            string field = Field.ToLowerInvariant();
            if ((field == "skill") != (Second != ""))
                throw Fail(Usage);
            CharacterData character = session.character.Characters.Find(row => row.Id == (uint)Miscs.ParseIntOr(Target))
                ?? throw Fail($"Character {Target} is not owned. Use /character add {Target} first.");
            int value = Miscs.ParseIntOr(First, -1);
            if (value < 0)
                throw Fail($"Invalid value {First}.");

            // Awaken's Enhance skill list, skills and the gate for new groups are validated in SetAwaken.
            switch (field)
            {
                case "level":
                    int maxLevel = MaxLevel(character);
                    if (value < 1 || value > maxLevel)
                        throw Fail($"Level must be 1-{maxLevel}.");
                    character.Level = value;
                    character.Exp = 0;
                    break;
                case "grade":
                    List<int> grades = Grades(character);
                    if (!grades.Contains(value))
                        throw Fail($"Grade must be one of {string.Join(",", grades)}.");
                    character.Grade = value;
                    break;
                case "quality":
                    List<int> qualities = Qualities(character);
                    if (!qualities.Contains(value))
                        throw Fail($"Quality must be one of {string.Join(",", qualities)}.");
                    character.Quality = value;
                    character.Star = 0;
                    session.character.UnlockQualityGatedSkills(character, session.player.GatherRewards);
                    break;
                case "star":
                    int maxStar = MaxStar(character, character.Quality);
                    if (value > maxStar)
                        throw Fail($"Star must be 0-{maxStar} at quality {character.Quality}.");
                    character.Star = value;
                    break;
                case "trust":
                    List<int> trust = TrustLevels(character);
                    if (!trust.Contains(value))
                        throw Fail($"Trust level must be {trust.Min()}-{trust.Max()}.");
                    character.TrustLv = value;
                    character.TrustExp = 0;
                    break;
                case "awaken":
                    SetAwaken(character, value);
                    break;
                case "skill":
                    SetSkill(character, value, Miscs.ParseIntOr(Second, -1));
                    break;
                default:
                    throw Fail(Usage);
            }

            SaveAndPush([character], [], [], false);
        }

        void SetSkill(CharacterData character, int skillId, int level) => PlayerBuild.SetSkillLevel(session, character, skillId, level);

        void SetAwaken(CharacterData character, int? requested) => PlayerBuild.SetAwaken(session, character, requested);

        // ---- max ----

        void Max(bool gear)
        {
            List<CharacterData> targets = Target == "all"
                ? session.character.Characters.ToList()
                : [session.character.Characters.Find(row => row.Id == (uint)Miscs.ParseIntOr(Target))
                    ?? throw Fail($"Character {Target} is not owned. Use /character add {Target} first.")];
            List<EquipData> changedEquips = [];
            List<int> newGatherIds = [];
            List<string> notes = [];
            foreach (CharacterData character in targets)
            {
                MaxProgress(character, newGatherIds);
                if (gear)
                    notes.Add(WearRecommendedGear(character, changedEquips));
                MaxSkills(character);
            }
            SaveAndPush(targets, changedEquips, newGatherIds, newGatherIds.Count > 0);
            if (gear)
                throw Fail(string.Join(" ", notes));
        }

        void MaxProgress(CharacterData character, List<int> newGatherIds) => PlayerBuild.MaxProgress(session, character, newGatherIds);

        void MaxSkills(CharacterData character) => PlayerBuild.MaxSkills(session, character);

        // TeamRecommendBaseCharacter: the highest-investment authored loadout for the character.
        string WearRecommendedGear(CharacterData character, List<EquipData> changed)
        {
            CharacterTable template = Template(character);
            TeamRecommendBaseCharacterTable? recommended = TableReaderV2.Parse<TeamRecommendBaseCharacterTable>()
                .Where(row => row.CharacterId == character.Id)
                .OrderByDescending(row => row.CharacterQualityStar).ThenByDescending(row => row.Id).FirstOrDefault();
            if (recommended is null)
                return $"{character.Id}: no recommended gear in TeamRecommendBaseCharacter.";

            List<string> parts = [];
            List<(int TemplateId, int Site)> loadout = [(recommended.WeaponId, 0)];
            for (int index = 0; index < recommended.EquipIds.Count; index++)
                loadout.Add((recommended.EquipIds[index], index + 1));
            foreach ((int templateId, int site) in loadout.Where(entry => entry.TemplateId > 0))
            {
                EquipTable? equip = Character.ResolveEquipTemplate((uint)templateId);
                if (equip is null || equip.Site != site
                    || (site == 0 && equip.Type != template.EquipType)
                    || (equip.CharacterId != 0 && equip.CharacterId != (int)character.Id))
                {
                    parts.Add($"{templateId} skipped (not wearable at site {site})");
                    continue;
                }

                EquipData? target = session.character.Equips.Find(row => row.TemplateId == (uint)templateId && row.CharacterId == (int)character.Id)
                    ?? session.character.Equips.Find(row => row.TemplateId == (uint)templateId && row.CharacterId == 0);
                string source = target is null ? "granted" : "owned";
                target ??= session.character.AddEquip((uint)templateId);
                if (target is null)
                {
                    parts.Add($"{templateId} skipped (cannot be granted)");
                    continue;
                }

                foreach (EquipData previous in session.character.Equips.Where(row => row.Id != target.Id
                             && row.CharacterId == (int)character.Id
                             && TableReaderV2.Parse<EquipTable>().Find(table => table.Id == row.TemplateId)?.Site == site))
                {
                    previous.CharacterId = 0;
                    changed.Add(previous);
                }
                target.CharacterId = (int)character.Id;
                target.IsRecycle = false;
                changed.Add(target);
                parts.Add($"{templateId} {source}");
            }
            return $"{character.Id} gear (TeamRecommendBaseCharacter {recommended.Id}): {string.Join(", ", parts)}; " +
                "levels and resonances are not changed (use /equip).";
        }

        // ---- persistence and pushes ----

        void SaveAndPush(List<CharacterData> characters, List<EquipData> equips, List<int> gatherIds, bool playerChanged)
        {
            List<HeadPortraitList> grantedHeads = [];
            bool evolutionHeadsChanged = EvolutionHeadPortraitModule.ReconcileOwnedCharacters(session, grantedHeads);
            session.character.SaveChecked();
            if (playerChanged || evolutionHeadsChanged)
                session.player.SaveChecked();
            foreach (int id in gatherIds)
                session.SendPush(new NotifyGatherReward { Id = id });
            if (grantedHeads.Count > 0)
                session.SendPush(new NotifyHeadPortraitInfos { Heads = grantedHeads });
            if (evolutionHeadsChanged)
                session.SendPush(EvolutionHeadPortraitModule.BuildNotify(session.player));
            if (equips.Count > 0)
                session.SendPush(new NotifyEquipDataList { EquipDataList = equips.DistinctBy(equip => equip.Id).ToList() });
            session.SendPush(new NotifyCharacterDataList { CharacterDataList = characters });
        }
    }
}
