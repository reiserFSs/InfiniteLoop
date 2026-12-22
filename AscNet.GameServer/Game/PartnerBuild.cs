using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.partner;

namespace AscNet.GameServer.Game;

/// <summary>
/// Partner (CUB) steps shared by the in-game /cub command and the database tool. Each step changes the partner in memory
/// and returns the command's feedback text; callers save, push and sync the archive. Limits come from the partner tables.
/// </summary>
internal static class PartnerBuild
{
    public static string Name(int templateId) =>
        TableReaderV2.Parse<PartnerTable>().Find(row => row.Id == templateId)?.Name ?? "?";

    /// <summary>Templates that can be owned: in the partner table and with a skill configuration.</summary>
    public static HashSet<int> AddableTemplates() =>
        TableReaderV2.Parse<PartnerTable>().Select(row => row.Id)
            .Intersect(TableReaderV2.Parse<PartnerSkillTable>().Select(row => row.PartnerId))
            .ToHashSet();

    public static PartnerBreakThroughTable? BreakThrough(int templateId, int breakTimes) =>
        TableReaderV2.Parse<PartnerBreakThroughTable>().Find(row => row.PartnerId == templateId && row.BreakTimes == breakTimes);

    public static List<PartnerBreakThroughTable> BreakThroughs(int templateId) =>
        TableReaderV2.Parse<PartnerBreakThroughTable>().Where(row => row.PartnerId == templateId).OrderBy(row => row.BreakTimes).ToList();

    public static List<PartnerQualityTable> Qualities(int templateId) =>
        TableReaderV2.Parse<PartnerQualityTable>().Where(row => row.PartnerId == templateId).OrderBy(row => row.Quality).ToList();

    public static int SkillMax(int skillId) =>
        TableReaderV2.Parse<PartnerSkillEffectTable>().Where(row => row.SkillId == skillId).Select(row => row.Level).DefaultIfEmpty(0).Max();

    // Cumulative chip count that fills the quality (the top quality has no star costs: it keeps the previous count).
    static int FullStars(List<PartnerQualityTable> rows, int quality) =>
        rows.Where(r => r.Quality <= quality).Select(r => r.StarCostChipCount.LastOrDefault(v => v > 0)).LastOrDefault(v => v > 0);

    /// <summary>Adds one partner of the template to the player's characters document and returns it.</summary>
    public static PartnerData Add(Session session, int templateId)
    {
        session.character.Partners ??= [];
        PartnerData partner = PartnerModule.CreatePartner(PartnerModule.AllocatePartnerId(session.character), templateId);
        session.character.Partners.Add(partner);
        return partner;
    }

    public static string SetLevel(PartnerData partner, int level, int? breakTimes)
    {
        int bt = breakTimes ?? partner.BreakThrough;
        PartnerBreakThroughTable row = BreakThrough(partner.TemplateId, bt)
            ?? throw new PlayerBuildException($"Overclock {bt} does not exist for partner {partner.TemplateId} ({string.Join(", ", TableReaderV2.Parse<PartnerBreakThroughTable>().Where(r => r.PartnerId == partner.TemplateId).Select(r => r.BreakTimes))}).");
        if (level < 1 || level > row.LevelLimit || !PartnerModule.GetLevelTemplate(row.LevelUpTemplateId).Any(l => l.Level == level))
            throw new PlayerBuildException($"Level must be 1-{row.LevelLimit} at overclock {bt}.");
        partner.BreakThrough = bt;
        partner.Level = level;
        partner.Exp = 0;
        return $"Partner {partner.Id}: level {level}/{row.LevelLimit}, overclock {bt}.";
    }

    public static string SetQuality(PartnerData partner, int quality)
    {
        List<PartnerQualityTable> rows = Qualities(partner.TemplateId);
        PartnerQualityTable row = rows.Find(r => r.Quality == quality)
            ?? throw new PlayerBuildException($"Quality must be one of {string.Join(", ", rows.Select(r => r.Quality))} for partner {partner.TemplateId}.");
        ApplyQuality(partner, rows, row, atFullStars: false);
        return $"Partner {partner.Id}: quality {quality}, stars {partner.StarSchedule}.";
    }

    // Evolution keeps the cumulative chip count (PartnerEvolutionRequest), so a quality starts at the previous quality's full count.
    static void ApplyQuality(PartnerData partner, List<PartnerQualityTable> rows, PartnerQualityTable row, bool atFullStars)
    {
        partner.Quality = row.Quality;
        partner.StarSchedule = FullStars(rows, atFullStars ? row.Quality : row.Quality - 1);
        // Passive wear slots are limited by the quality's SkillColumnCount (PartnerSkillWearRequest).
        int excess = partner.SkillList.Count(s => s.Type == 2 && s.IsWear) - row.SkillColumnCount;
        foreach (PartnerSkillData skill in Enumerable.Reverse(partner.SkillList).Where(s => s.Type == 2 && s.IsWear).Take(Math.Max(0, excess)))
            skill.IsWear = false;
    }

    public static string SetSkill(PartnerData partner, int skillId, int level)
    {
        PartnerSkillData? skill = partner.SkillList.Find(s => s.Id == skillId);
        if (skill is null)
        {
            // Main skills change id with the carrier element; accept any sibling of the partner's current main skill.
            PartnerSkillData? main = partner.SkillList.Find(s => s.Type == 1);
            if (main is not null && TableReaderV2.Parse<PartnerMainSkillGroupTable>().Any(group =>
                    partner.UnlockSkillGroup.Contains(group.Id) && group.SkillId.Contains(skillId) && group.SkillId.Contains(main.Id)))
                skill = main;
        }
        if (skill is null)
            throw new PlayerBuildException($"Partner {partner.Id} has no skill {skillId} (has {string.Join(", ", partner.SkillList.Select(s => s.Id))}).");
        int max = SkillMax(skill.Id);
        if (max == 0 || level < 1 || level > max)
            throw new PlayerBuildException($"Skill level must be 1-{max}.");
        skill.Level = level;
        return $"Partner {partner.Id}: skill {skill.Id} level {level}/{max}.";
    }

    public static string MaxOut(PartnerData partner)
    {
        List<PartnerQualityTable> rows = Qualities(partner.TemplateId);
        PartnerBreakThroughTable? top = TableReaderV2.Parse<PartnerBreakThroughTable>()
            .Where(r => r.PartnerId == partner.TemplateId).OrderBy(r => r.BreakTimes).LastOrDefault();
        if (rows.Count == 0 || top is null || partner.SkillList.Any(s => SkillMax(s.Id) == 0))
            throw new PlayerBuildException($"Partner {partner.Id} ({partner.TemplateId}) has incomplete partner tables.");
        ApplyQuality(partner, rows, rows[^1], atFullStars: true);
        partner.BreakThrough = top.BreakTimes;
        partner.Level = top.LevelLimit;
        partner.Exp = 0;
        foreach (PartnerSkillData skill in partner.SkillList)
            skill.Level = SkillMax(skill.Id);
        return $"Partner {partner.Id} maxed.";
    }
}
