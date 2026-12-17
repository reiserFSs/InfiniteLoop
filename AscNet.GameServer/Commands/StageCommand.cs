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
                List<StageTable> stages = TableReaderV2.Parse<StageTable>()
                    .Where(x => x.StageId >= 10000000 && x.StageId <= 20000000)
                    .ToList();
                session.stage.Stages.Clear();
                foreach (var stageData in stages)
                {
                    session.stage.Stages.Add(stageData.StageId, new()
                    {
                        StageId = stageData.StageId,
                        StarsMark = 7,
                        Passed = true,
                        PassTimesToday = 0,
                        PassTimesTotal = 1,
                        BuyCount = 0,
                        Score = 0,
                        LastPassTime = DateTimeOffset.Now.ToUnixTimeSeconds(),
                        RefreshTime = DateTimeOffset.Now.ToUnixTimeSeconds(),
                        CreateTime = DateTimeOffset.Now.ToUnixTimeSeconds(),
                        BestRecordTime = 0,
                        LastRecordTime = 0,
                        BestCardIds = new List<long> { 1021001 },
                        LastCardIds = new List<long> { 1021001 }
                    });
                }

                List<int> newlyUnlocked = FightModule.GrantUnlockEventsForStages(session.stage, stages);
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
                StageTable? stageData = TableReaderV2.Parse<StageTable>().Find(x => x.StageId == int.Parse(TargetStage));
                if (stageData is null)
                    return;

                StageDatum? addedStage = null;
                if (!session.stage.Stages.ContainsKey(stageData.StageId))
                {
                    addedStage = new()
                    {
                        StageId = stageData.StageId,
                        StarsMark = 7,
                        Passed = true,
                        PassTimesToday = 0,
                        PassTimesTotal = 1,
                        BuyCount = 0,
                        Score = 0,
                        LastPassTime = DateTimeOffset.Now.ToUnixTimeSeconds(),
                        RefreshTime = DateTimeOffset.Now.ToUnixTimeSeconds(),
                        CreateTime = DateTimeOffset.Now.ToUnixTimeSeconds(),
                        BestRecordTime = 0,
                        LastRecordTime = 0,
                        BestCardIds = new List<long> { 1021001 },
                        LastCardIds = new List<long> { 1021001 }
                    };
                    session.stage.Stages.Add(stageData.StageId, addedStage);
                }

                List<int> newlyUnlocked = FightModule.GrantUnlockEventsForStages(session.stage, [stageData]);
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
