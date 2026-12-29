using AscNet.Common.Database;
using AscNet.Table.V2.share.dlcworld.dlcrelink;

namespace AscNet.GameServer.Handlers;

/// <summary>Read access to the DlcRelink tables and rules for the database tool (<see cref="Game.OfflineRelink"/>).</summary>
public static partial class DlcRelinkModule
{
    internal static PlayerDlcRelinkState ToolState(Player player) => EnsureState(player, Clock(), out _);

    internal static IReadOnlyList<DlcRelinkCharacterTable> ToolStyles(int characterId) =>
        CharactersByCharId.Value.TryGetValue(characterId, out var styles) ? styles : [];

    internal static int ToolMaxLevel(int characterId) => CharacterMaxLevels.Value.GetValueOrDefault(characterId, 1);

    internal static int ToolLevelExp(int characterId, int level) =>
        CharacterLevels.Value.TryGetValue((characterId, level), out var row) ? row.Exp : 0;

    /// <summary>Talent points a character has at a level: what each level up to it gives, as levelling up adds them.</summary>
    internal static int ToolTalentPointsAt(int characterId, int level)
    {
        int total = 0;
        for (int lv = 1; lv <= level; lv++)
            total += GetCharacterLevelTalentPoint(characterId, lv);
        return total;
    }

    internal static IReadOnlyList<DlcRelinkTalentGroupTable> ToolTreeNodes(int treeId) =>
        TalentGroupsByTreeId.Value.TryGetValue(treeId, out var nodes) ? nodes : [];

    internal static int ToolTalentMaxLevel(int talentId) => TalentMaxLevels.Value.GetValueOrDefault(talentId, 0);

    internal static DlcRelinkTalentTable? ToolTalent(int talentId, int level) =>
        Talents.Value.TryGetValue((talentId, level), out var row) ? row : null;

    internal static DlcRelinkTalentTemplateTable? ToolTalentTemplate(int characterId, int styleType) =>
        TalentTemplates.Value.TryGetValue(characterId * 10 + styleType, out var row) ? row : null;

    internal static void ToolReconcileTalents(DlcRelinkTalentTreeRecord tree, IReadOnlyList<DlcRelinkTalentGroupTable> nodes) =>
        ReconcileTalentStates(tree, nodes.ToList());

    internal static void ToolMarkTalentPaid(DlcRelinkTalentRecord talent, int level) =>
        talent.PaidCostBitmap = SetTalentLevelCostPaid(talent.PaidCostBitmap, level);

    internal static void ToolEnsureTrees(DlcRelinkCharacterRecord character) => EnsureCharacterTrees(character);

    internal static IReadOnlyDictionary<int, DlcRelinkItemTable> ToolItems => RelinkItemsTable.Value;

    internal static IReadOnlyDictionary<int, DlcRelinkEquipTable> ToolEquips => Equips.Value;

    internal static IReadOnlyDictionary<int, DlcRelinkFactorDescTable> ToolFactorDescs => FactorDescs.Value;

    internal static IReadOnlyDictionary<int, DlcRelinkChapterTable> ToolChapters => Chapters.Value;

    internal static IReadOnlyDictionary<int, DlcRelinkLevelTable> ToolLevels => Levels.Value;

    internal static IReadOnlyList<DlcRelinkFinalRankingTable> ToolRanks => FinalRankingsSorted.Value;

    internal static int ToolRankForScore(int score) => ResolveRankIdForScore(score);

    internal static HashSet<long> ToolWornEquipUids(PlayerDlcRelinkState state) => CollectAllWornEquipUids(state);

    internal static bool ToolRemoveFromPresets(PlayerDlcRelinkState state, HashSet<long> uids) => RemoveEquipsFromPresets(state, uids);
}
