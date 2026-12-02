using System.Buffers;
using AscNet.Common.MsgPack;
using MessagePack;

namespace AscNet.GameServer.Handlers;

[MessagePackObject(true, AllowPrivate = true)]
internal sealed class AndroidSharePlatformConfig
{
    public string Id { get; set; } = string.Empty;
    public List<long> SdkId { get; set; } = new();
}

internal static class AndroidNotifyLoginSerializer
{
    private static readonly MessagePackSerializerOptions AndroidOptions = MessagePackSerializerOptions.Standard
        .WithCompression(MessagePackCompression.None);

    internal static byte[] Serialize(NotifyLogin payload, bool isAndroid, IReadOnlyList<AndroidSharePlatformConfig>? shareRows = null)
    {
        byte[] canonical = MessagePackSerializer.Serialize(payload, AndroidOptions);
        if (!isAndroid)
            return canonical;

        ReadOnlySequence<byte> input = new(canonical);
        MessagePackReader reader = new(input);
        int count = reader.ReadMapHeader();
        List<KeyValuePair<string, byte[]>> fields = new(count + 2);
        bool hasShareRows = false;
        bool hasKeyPadSetting = false;
        byte[] shareValue = MessagePackSerializer.Serialize(shareRows ?? Array.Empty<AndroidSharePlatformConfig>(), AndroidOptions);

        for (int i = 0; i < count; i++)
        {
            string key = reader.ReadString()!;
            SequencePosition start = reader.Position;
            reader.Skip();
            byte[] rawValue = input.Slice(start, reader.Position).ToArray();
            if (key == "SharePlatformConfigList")
            {
                fields.Add(new(key, shareValue));
                hasShareRows = true;
            }
            else if (key == "KeyPadSetting")
            {
                fields.Add(new(key, [0xc0]));
                hasKeyPadSetting = true;
            }
            else
            {
                fields.Add(new(key, rawValue));
            }
        }

        if (!hasShareRows)
            fields.Add(new("SharePlatformConfigList", shareValue));
        if (!hasKeyPadSetting)
            fields.Add(new("KeyPadSetting", [0xc0]));

        ArrayBufferWriter<byte> buffer = new();
        MessagePackWriter writer = new(buffer);
        writer.WriteMapHeader(fields.Count);
        foreach ((string key, byte[] value) in fields)
        {
            writer.Write(key);
            writer.WriteRaw(value);
        }
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }
}
