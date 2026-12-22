using AscNet.Common.Database;
using AscNet.Common.Util;
using AscNet.Table.V2.share.fuben.arena;

namespace AscNet.GameServer.Handlers
{
    // What the database tool's War Zone screen shows. It reads the saved state as it is (no login reconciliation, so a
    // read never changes anything); the tool's writes go through the /warzone command steps.
    internal partial class ArenaModule
    {
        internal sealed record ToolZone(int AreaId, string Name, IReadOnlyList<string> Elements, string Type, bool Regular);

        internal sealed record ToolView(int TierId, string TierName, int ChallengeId, IReadOnlyList<(int Id, string Name)> Tiers,
            int ZoneOverride, IReadOnlyList<ToolZone> Zones, IReadOnlyList<int> ActiveZones, int Fluctuation, int Point,
            int ContributeScore, bool Joined, bool TierAvailable);

        internal static ToolView ToolRead(Player player)
        {
            SimulatedBattlefieldState state = player.SimulatedBattlefield ?? new SimulatedBattlefieldState();
            int playerLevel = checked((int)player.PlayerData.Level);
            IReadOnlyList<(int Id, string Name)> tiers = TableReaderV2.Parse<ArenaLevelTable>()
                .Where(level => Challenges.Value.Any(challenge => challenge.ArenaLv == level.Id
                    && playerLevel >= challenge.MinLv && playerLevel <= challenge.MaxLv))
                .Select(level => (level.Id, level.Name))
                .OrderBy(level => level.Id)
                .ToArray();
            ChallengeAreaTable? challenge = Challenges.Value
                .Where(x => x.ArenaLv == state.ArenaLevel && playerLevel >= x.MinLv && playerLevel <= x.MaxLv)
                .OrderBy(x => x.ChallengeId).FirstOrDefault();
            List<ToolZone> zones = [];
            List<int> active = [];
            if (challenge is not null)
            {
                HashSet<int> grouped = GroupedAreaIds(challenge);
                zones = GetZoneCandidates(challenge)
                    .Select(areaId => AreaStages.Value[areaId])
                    .OrderBy(area => grouped.Contains(area.Id) ? 0 : 1)
                    .ThenBy(area => area.Id)
                    .Select(area => new ToolZone(area.Id, area.Name, ZoneElements(area), ZoneType(area), grouped.Contains(area.Id)))
                    .ToList();
                if (state.ArenaActivityNo > 0)
                    active = SelectedAreas(state.ArenaActivityNo, player.PlayerData.Id, challenge, state.ArenaZoneOverrideAreaId);
            }
            return new ToolView(state.ArenaLevel, TierName(state.ArenaLevel), state.ArenaChallengeId, tiers, state.ArenaZoneOverrideAreaId,
                zones, active, state.ArenaFluctuationLevel, state.ArenaPoint, state.ArenaContributeScore, state.ArenaJoined, challenge is not null);
        }
    }
}
