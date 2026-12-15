using MessagePack;

namespace AscNet.Common.MsgPack;

[MessagePackObject(true)]
public sealed class ChangeMainUiSkinRequest
{
    public int MainUiSkinId { get; set; }
}

[MessagePackObject(true)]
public sealed class ChangeMainUiSkinResponse
{
    public int Code { get; set; }
}

[MessagePackObject(true)]
public sealed class NotifyAddMainUiSkin
{
    public int MainUiSkinId { get; set; }
}
