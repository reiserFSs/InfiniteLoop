using MessagePack;

namespace AscNet.Common.MsgPack
{
    // EnterWorld/GetEnterWorldData PlayerData; each slice adds fields in BigWorldPlayerData.<Area>.cs.
    [MessagePackObject(true)]
    public partial class BigWorldPlayerData
    {
    }

    // EnterWorld/GetEnterWorldData MainlinePlayerData (UniverseType 2); Mainline slice extends in its own partial file.
    [MessagePackObject(true)]
    public partial class BigWorldMainlinePlayerData
    {
    }
}
