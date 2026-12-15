using MessagePack;

namespace AscNet.Common.MsgPack
{
    [MessagePackObject(true)]
    public class BigWorldCommanderPeakData
    {
        public int VersionId { get; set; }
        public int PeakLevel { get; set; }
        public long PeakExp { get; set; }
        public int TotalPoints { get; set; }
        public int UsedPoints { get; set; }
        public Dictionary<int, int> ModuleLevels { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class BigWorldCommanderData
    {
        public int BaseLevel { get; set; }
        public long BaseExp { get; set; }
        public List<int> UnlockedSkills { get; set; } = new();
        public int CurVersionId { get; set; }
        public List<BigWorldCommanderPeakData> PeakDataList { get; set; } = new();
        public Dictionary<int, int> SupplyByVersion { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class CommanderDataRequest
    {
    }

    [MessagePackObject(true)]
    public class CommanderDataResponse
    {
        public int Code { get; set; }
        public BigWorldCommanderData? CommanderData { get; set; }
    }

    [MessagePackObject(true)]
    public class CommanderUnlockSkillRequest
    {
        public int SkillId { get; set; }
    }

    [MessagePackObject(true)]
    public class CommanderUnlockSkillResponse
    {
        public int Code { get; set; }
        public List<int> UnlockedSkills { get; set; } = new();
    }

    [MessagePackObject(true)]
    public class CommanderModuleUpRequest
    {
        public int VersionId { get; set; }
        public int ModuleId { get; set; }
        public int TargetLevel { get; set; }
    }

    [MessagePackObject(true)]
    public class CommanderModuleUpResponse
    {
        public int Code { get; set; }
        public BigWorldCommanderPeakData? PeakData { get; set; }
    }

    [MessagePackObject(true)]
    public class CommanderAllocatePeakRequest
    {
        public int VersionId { get; set; }
        public Dictionary<int, int>? ModuleLevels { get; set; }
    }

    [MessagePackObject(true)]
    public class CommanderAllocatePeakResponse
    {
        public int Code { get; set; }
        public BigWorldCommanderPeakData? PeakData { get; set; }
    }

    [MessagePackObject(true)]
    public class CommanderModuleResetRequest
    {
        public int VersionId { get; set; }
    }

    [MessagePackObject(true)]
    public class CommanderModuleResetResponse
    {
        public int Code { get; set; }
        public BigWorldCommanderPeakData? PeakData { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyCommanderLevelUpdate
    {
        public int BaseLevel { get; set; }
        public long BaseExp { get; set; }
        public int VersionId { get; set; }
        public int Supply { get; set; }
        public List<int>? UnlockedSkills { get; set; }
        public BigWorldCommanderPeakData? PeakData { get; set; }
        public bool BaseLevelUp { get; set; }
        public List<int>? AutoUnlockedSkills { get; set; }
    }

    [MessagePackObject(true)]
    public class NotifyCommanderSkillUnlocked
    {
        public int SkillId { get; set; }
        public List<int> UnlockedSkills { get; set; } = new();
    }
}
