using AscNet.Table.V2.share.fuben.transfinitetower;

namespace AscNet.GameServer.Handlers;

// Read helpers for the database tool's Overclock Simulation screen. They change nothing.
internal static partial class TransfiniteTowerModule
{
    /// <summary>The activity open now, or null when none is.</summary>
    internal static TransfiniteTowerActivityTable? ToolOpenActivity() => OpenActivity(Clock());

    /// <summary>The chapter's table row, when there is one.</summary>
    internal static TransfiniteTowerChapterTable? ToolChapter(int chapterId) => Chapters.Value.GetValueOrDefault(chapterId);

    /// <summary>How many floors a chapter has.</summary>
    internal static int ToolStageCount(TransfiniteTowerChapterTable chapter) => StageCount(chapter);
}
