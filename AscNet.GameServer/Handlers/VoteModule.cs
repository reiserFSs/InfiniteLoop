using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.equip.equipguide;
using MessagePack;

namespace AscNet.GameServer.Handlers
{
    [MessagePackObject(true)]
    public sealed class AddVoteRequest
    {
        public int VoteId { get; set; }
    }

    [MessagePackObject(true)]
    public sealed class AddVoteResponse
    {
        public int Code { get; set; }
    }

    internal class VoteModule
    {
        private readonly record struct VoteGroupDefinition(int GroupId, int[] VoteIds);

        // AscNet policy: no server VoteGroup table ships in the client dump; group EquipRecommend rows by ID prefix.
        private static readonly Lazy<(VoteGroupDefinition[] Groups, Dictionary<int, int> VoteIdToGroupId)> VoteCatalog = new(() =>
        {
            int[] voteIds = TableReaderV2
                .Parse<EquipRecommendTable>()
                .Select(row => row.Id)
                .Where(id => id > 0)
                .Distinct()
                .Order()
                .ToArray();

            Dictionary<int, List<int>> byGroup = new();
            Dictionary<int, int> voteToGroup = new(voteIds.Length);
            foreach (int voteId in voteIds)
            {
                int groupId = ResolveGroupId(voteId);
                if (!byGroup.TryGetValue(groupId, out List<int>? members))
                {
                    members = new List<int>();
                    byGroup[groupId] = members;
                }
                members.Add(voteId);
                voteToGroup[voteId] = groupId;
            }

            VoteGroupDefinition[] groups = byGroup
                .OrderBy(entry => entry.Key)
                .Select(entry => new VoteGroupDefinition(entry.Key, entry.Value.ToArray()))
                .ToArray();

            return (groups, voteToGroup);
        });

        private static int ResolveGroupId(int voteId) =>
            voteId < 10_000 ? voteId - (voteId % 10) : voteId - (voteId % 100);

        [RequestPacketHandler("GetVoteGroupListRequest")]
        public static void GetVoteGroupListRequestHandler(Session session, Packet.Request packet)
        {
            GetVoteGroupListResponse response = new();
            Dictionary<int, int> tallies = VoteRecord.LoadTallies();

            foreach (VoteGroupDefinition group in VoteCatalog.Value.Groups)
            {
                response.VoteGroupList.Add(new()
                {
                    Id = group.GroupId,
                    TimeToClose = 0,
                    VoteDic = group.VoteIds.ToDictionary(
                        id => (dynamic)id,
                        id => (dynamic)tallies.GetValueOrDefault(id, 0))
                });
            }

            session.SendResponse(response, packet.Id);
        }

        [RequestPacketHandler("AddVoteRequest")]
        public static void AddVoteRequestHandler(Session session, Packet.Request packet)
        {
            AddVoteRequest request = packet.Deserialize<AddVoteRequest>();
            if (!VoteCatalog.Value.VoteIdToGroupId.TryGetValue(request.VoteId, out int groupId))
            {
                session.SendResponse(new AddVoteResponse { Code = 20043006 }, packet.Id);
                return;
            }

            if (session.player.VoteAlarmData.Any(value => value.Id == groupId))
            {
                session.SendResponse(new AddVoteResponse { Code = 20043005 }, packet.Id);
                return;
            }

            session.player.VoteAlarmData.Add(new VoteAlarmData
            {
                Id = groupId,
                SelectId = request.VoteId
            });
            session.player.Save();
            VoteRecord.IncrementVote(groupId, request.VoteId);
            session.SendPush(new NotifyVoteData { VoteAlarmDic = session.player.VoteAlarmData });
            session.SendResponse(new AddVoteResponse(), packet.Id);
        }
    }
}
