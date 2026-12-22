using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.fuben;

namespace AscNet.GameServer.Commands
{
    [CommandName("stage")]
    internal class StageCommand : Command
    {
        public StageCommand(Session session, string[] args, bool validate = true) : base(session, args, validate) { }

        [Argument(0, @"^[0-9]+$|^all$|^borderpact$|^sequencepact$", "The target stage, 'all', 'borderpact', or 'sequencepact'")]
        string TargetStage { get; set; } = string.Empty;

        public override string Help => "Modify the stage completion status of the account.";

        public override void Execute()
        {
            if (TargetStage == "all")
            {
                List<int> newlyUnlocked = StageClears.ClearAll(session.stage);
                session.stage.Save();
                session.SendPush(new NotifyStageData() { StageList = session.stage.Stages.Select(x => x.Value).ToList() });
                foreach (int hiddenStageId in newlyUnlocked)
                    session.SendPush(new NotifyUnlockHideStage { UnlockHideStage = hiddenStageId });
            }
            else if (TargetStage == "borderpact")
            {
                (int chapters, int groups) = AssignModule.ClearAll(session);
                throw new CommandMessageCallbackException($"Cleared all {chapters} Border Pact chapters ({groups} groups).");
            }
            else if (TargetStage == "sequencepact")
            {
                int chapters = AwarenessModule.ClearAll(session);
                throw new CommandMessageCallbackException($"Cleared all {chapters} Sequence Pact chapters.");
            }
            else
            {
                StageTable? stageData = StageClears.Find(int.Parse(TargetStage));
                if (stageData is null)
                    return;

                StageDatum? addedStage = StageClears.AddIfMissing(session.stage, stageData);
                List<int> newlyUnlocked = StageClears.GrantUnlockEvents(session.stage, [stageData]);
                if (addedStage is not null || newlyUnlocked.Count > 0)
                    session.stage.Save();
                if (addedStage is not null)
                    session.SendPush(new NotifyStageData() { StageList = new() { addedStage } });
                foreach (int hiddenStageId in newlyUnlocked)
                    session.SendPush(new NotifyUnlockHideStage { UnlockHideStage = hiddenStageId });
            }
        }
    }
}
