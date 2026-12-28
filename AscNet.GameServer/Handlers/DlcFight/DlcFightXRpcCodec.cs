using System.Buffers;
using AscNet.GameServer.Handlers.BigWorld;
using MessagePack;

namespace AscNet.GameServer.Handlers.DlcFight;

internal readonly record struct DlcFightXRpcEnvelope(
    string PacketName,
    string RpcName,
    byte[] Args,
    byte ControllerId,
    int LevelId,
    byte TargetControllerId,
    int ActorUuid);

internal readonly record struct DlcFightActorReplicateInfo(
    string ActorTypeName,
    byte[]? Content,
    byte ControllerId,
    int LevelId,
    bool IsAi,
    int ActorUuid,
    int ParentUuid,
    int ControllerIncId,
    int PlayerId);

internal readonly record struct DlcFightNpcSummary(
    int TemplateId,
    int LevelBaseTableId,
    int LevelInstTableId,
    int Camp,
    bool IsPlayer);

/// <summary>
/// Zero-re-serialization 7.0 StatusSync XRpc inspector and server-side XRpc envelope builder.
/// Inspects positional MessagePack headers via <see cref="MessagePackReader"/> so passthrough
/// combat frames forward bit-identical bytes.
/// </summary>
internal static class DlcFightXRpcCodec
{
    internal const byte ServerControllerId = BigWorldXRpc.ServerControllerId; // 15

    internal static bool IsXRpcPacketName(string? name) =>
        name is "XRpcCommon"
            or "XRpcActorAction"
            or "XRpcComponentAction"
            or "XRpcActorReplicate"
            or "XRpcActorReplicateList"
            or "XRpcMerger";

    internal static byte[] BuildCommon(string rpcName, byte[] args, int levelId, byte targetControllerId = 0, byte controllerId = ServerControllerId)
    {
        ArrayBufferWriter<byte> buffer = new();
        MessagePackWriter writer = new(buffer);
        writer.WriteArrayHeader(5);
        writer.Write(rpcName);
        writer.Write(args);
        writer.Write(controllerId);
        BigWorldXRpc.WriteInt(ref writer, levelId);
        writer.Write(targetControllerId);
        writer.Flush();
        return buffer.WrittenMemory.ToArray();
    }

    internal static byte[] BuildActorAction(string rpcName, byte[] args, int levelId, int actorUuid, byte targetControllerId = 0, byte controllerId = ServerControllerId) =>
        BuildActorTargeted(rpcName, args, levelId, actorUuid, targetControllerId, controllerId);

    internal static byte[] BuildComponentAction(string rpcName, byte[] args, int levelId, int actorUuid, byte targetControllerId = 0, byte controllerId = ServerControllerId) =>
        BuildActorTargeted(rpcName, args, levelId, actorUuid, targetControllerId, controllerId);

    private static byte[] BuildActorTargeted(string rpcName, byte[] args, int levelId, int actorUuid, byte targetControllerId, byte controllerId)
    {
        ArrayBufferWriter<byte> buffer = new();
        MessagePackWriter writer = new(buffer);
        writer.WriteArrayHeader(6);
        writer.Write(rpcName);
        writer.Write(args);
        writer.Write(controllerId);
        BigWorldXRpc.WriteInt(ref writer, levelId);
        writer.Write(targetControllerId);
        BigWorldXRpc.WriteInt(ref writer, actorUuid);
        writer.Flush();
        return buffer.WrittenMemory.ToArray();
    }

    internal static bool TryInspectActionEnvelope(string packetName, byte[] payload, out DlcFightXRpcEnvelope env)
    {
        env = default;
        if (payload is not { Length: > 0 })
            return false;
        try
        {
            MessagePackReader reader = new(payload);
            int count = reader.ReadArrayHeader();
            bool hasActor = packetName is "XRpcActorAction" or "XRpcComponentAction";
            if (count < (hasActor ? 6 : 5))
                return false;

            string rpcName = reader.ReadString() ?? string.Empty;
            byte[] args = ReadBinOrEmpty(ref reader);
            byte controllerId = ReadByteClamped(ref reader);
            int levelId = ReadInt32Safe(ref reader);
            byte targetControllerId = ReadByteClamped(ref reader);
            int actorUuid = hasActor ? ReadInt32Safe(ref reader) : 0;

            env = new DlcFightXRpcEnvelope(packetName, rpcName, args, controllerId, levelId, targetControllerId, actorUuid);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryInspectActorReplicate(byte[] payload, out DlcFightActorReplicateInfo info)
    {
        info = default;
        if (payload is not { Length: > 0 })
            return false;
        try
        {
            MessagePackReader reader = new(payload);
            return TryReadActorReplicate(ref reader, out info);
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryInspectActorReplicateList(byte[] payload, out List<DlcFightActorReplicateInfo> infos)
    {
        infos = new();
        if (payload is not { Length: > 0 })
            return false;
        try
        {
            MessagePackReader reader = new(payload);
            int outerCount = reader.ReadArrayHeader();
            if (outerCount < 1 || reader.TryReadNil())
                return true;
            int innerCount = reader.ReadArrayHeader();
            for (int i = 0; i < innerCount; i++)
            {
                if (reader.TryReadNil())
                    continue;
                if (TryReadActorReplicate(ref reader, out var item))
                    infos.Add(item);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Unpacks 7.0 <c>XRpcMerger</c> (<c>[0] List&lt;XRpcBase&gt;</c>). Per <c>XRpcBaseFormatter</c>, each element
    /// is two consecutive MsgPack values: <c>string ConcreteTypeName</c> followed immediately by that subtype's
    /// positional array (NOT wrapped in a 2-element array).
    /// </summary>
    internal static bool TryUnpackMerger(byte[] payload, out List<(string PacketName, byte[] RawBytes)> entries)
    {
        entries = new();
        if (payload is not { Length: > 0 })
            return false;
        try
        {
            ReadOnlySequence<byte> seq = new(payload);
            MessagePackReader reader = new(seq);
            int outerCount = reader.ReadArrayHeader();
            if (outerCount < 1 || reader.TryReadNil())
                return true;
            int listCount = reader.ReadArrayHeader();
            for (int i = 0; i < listCount; i++)
            {
                if (reader.TryReadNil())
                    continue;
                string? typeName = reader.ReadString();
                if (string.IsNullOrEmpty(typeName))
                {
                    reader.Skip();
                    continue;
                }
                SequencePosition start = reader.Position;
                reader.Skip();
                SequencePosition end = reader.Position;
                byte[] rawSlice = seq.Slice(start, end).ToArray();
                entries.Add((typeName, rawSlice));
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryInspectRepNpc(byte[]? content, out DlcFightNpcSummary summary)
    {
        summary = default;
        if (content is not { Length: > 0 })
            return false;
        try
        {
            MessagePackReader reader = new(content);
            int count = reader.ReadArrayHeader();
            if (count < 6)
                return false;
            reader.Skip(); // [0] NpcData
            int templateId = ReadInt32Safe(ref reader);
            int levelBaseId = ReadInt32Safe(ref reader);
            int levelInstId = ReadInt32Safe(ref reader);
            int camp = ReadInt32Safe(ref reader);
            bool isPlayer = reader.NextMessagePackType == MessagePackType.Boolean && reader.ReadBoolean();
            summary = new DlcFightNpcSummary(templateId, levelBaseId, levelInstId, camp, isPlayer);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadActorReplicate(ref MessagePackReader reader, out DlcFightActorReplicateInfo info)
    {
        info = default;
        int count = reader.ReadArrayHeader();
        if (count < 10)
        {
            for (int i = 0; i < count; i++)
                reader.Skip();
            return false;
        }
        string actorType = reader.ReadString() ?? string.Empty;
        byte[]? content = ReadBinOrNull(ref reader);
        byte ctrlId = ReadByteClamped(ref reader);
        int levelId = ReadInt32Safe(ref reader);
        bool isAi = reader.NextMessagePackType == MessagePackType.Boolean && reader.ReadBoolean();
        int uuid = ReadInt32Safe(ref reader);
        int parentUuid = ReadInt32Safe(ref reader);
        reader.Skip(); // [7] Components
        int incId = ReadInt32Safe(ref reader);
        int playerId = ReadInt32Safe(ref reader);
        for (int i = 10; i < count; i++)
            reader.Skip();
        info = new DlcFightActorReplicateInfo(actorType, content, ctrlId, levelId, isAi, uuid, parentUuid, incId, playerId);
        return true;
    }

    internal static byte[] ReadBinOrEmpty(ref MessagePackReader reader)
    {
        if (reader.TryReadNil())
            return [];
        if (reader.NextMessagePackType == MessagePackType.Binary)
        {
            ReadOnlySequence<byte>? seq = reader.ReadBytes();
            return seq.HasValue ? seq.Value.ToArray() : [];
        }
        reader.Skip();
        return [];
    }

    internal static byte[]? ReadBinOrNull(ref MessagePackReader reader)
    {
        if (reader.TryReadNil())
            return null;
        if (reader.NextMessagePackType == MessagePackType.Binary)
        {
            ReadOnlySequence<byte>? seq = reader.ReadBytes();
            return seq.HasValue ? seq.Value.ToArray() : null;
        }
        reader.Skip();
        return null;
    }

    internal static int ReadInt32Safe(ref MessagePackReader reader)
    {
        if (reader.End || reader.TryReadNil())
            return 0;
        if (reader.NextMessagePackType == MessagePackType.Integer)
            return reader.ReadInt32();
        reader.Skip();
        return 0;
    }

    internal static float ReadFloatSafe(ref MessagePackReader reader)
    {
        if (reader.End || reader.TryReadNil())
            return 0f;
        return reader.NextMessagePackType switch
        {
            MessagePackType.Float => reader.ReadSingle(),
            MessagePackType.Integer => reader.ReadInt64(),
            _ => SkipAndZero(ref reader)
        };
    }

    private static float SkipAndZero(ref MessagePackReader reader)
    {
        reader.Skip();
        return 0f;
    }

    internal static bool ReadBoolSafe(ref MessagePackReader reader)
    {
        if (reader.End || reader.TryReadNil())
            return false;
        if (reader.NextMessagePackType == MessagePackType.Boolean)
            return reader.ReadBoolean();
        reader.Skip();
        return false;
    }

    internal static byte ReadByteClamped(ref MessagePackReader reader)
    {
        int v = ReadInt32Safe(ref reader);
        return (byte)Math.Clamp(v, 0, byte.MaxValue);
    }

    /// <summary>
    /// Rewrites embedded non-zero <c>PlayerId</c> fields in <c>XRpcActorReplicate</c> (<c>[9]</c>),
    /// <c>XRpcActorReplicateList</c> (<c>[0][i][9]</c>), and <c>XRpcActorAction</c> <c>RpcGameplayEmojiSend</c> (<c>Content[1]</c>)
    /// while preserving all surrounding MsgPack slices verbatim.
    /// </summary>
    internal static bool TryRewriteXRpcPlayerIds(
        string packetName,
        byte[] payload,
        Func<byte, int, int> mapPlayerId,
        out byte[] rewritten)
    {
        rewritten = payload;
        if (payload is not { Length: > 0 })
            return false;

        try
        {
            return packetName switch
            {
                "XRpcActorReplicate" => TryRewriteActorReplicatePlayerId(payload, mapPlayerId, out rewritten),
                "XRpcActorReplicateList" => TryRewriteActorReplicateListPlayerIds(payload, mapPlayerId, out rewritten),
                "XRpcActorAction" => TryRewriteEmojiSendPlayerId(payload, mapPlayerId, out rewritten),
                _ => false
            };
        }
        catch
        {
            rewritten = payload;
            return false;
        }
    }

    private static bool TryRewriteActorReplicatePlayerId(
        byte[] payload,
        Func<byte, int, int> mapPlayerId,
        out byte[] rewritten)
    {
        rewritten = payload;
        ReadOnlySequence<byte> seq = new(payload);
        MessagePackReader reader = new(seq);
        if (!TryRewriteActorReplicateFromReader(seq, ref reader, mapPlayerId, out byte[] updated))
            return false;
        rewritten = updated;
        return true;
    }

    private static bool TryRewriteActorReplicateFromReader(
        ReadOnlySequence<byte> seq,
        ref MessagePackReader reader,
        Func<byte, int, int> mapPlayerId,
        out byte[] updated)
    {
        updated = [];
        int count = reader.ReadArrayHeader();
        if (count < 10)
        {
            for (int i = 0; i < count; i++)
                reader.Skip();
            return false;
        }

        SequencePosition prefixStart = reader.Position;
        reader.Skip(); // [0] Name
        reader.Skip(); // [1] Content
        byte ctrlId = ReadByteClamped(ref reader); // [2] ControllerId
        for (int i = 3; i < 9; i++)
            reader.Skip(); // [3..8]
        SequencePosition prefixEnd = reader.Position;

        int playerId = ReadInt32Safe(ref reader); // [9] PlayerId
        SequencePosition suffixStart = reader.Position;
        for (int i = 10; i < count; i++)
            reader.Skip();
        SequencePosition suffixEnd = reader.Position;

        if (playerId == 0)
            return false;

        int mapped = mapPlayerId(ctrlId, playerId);
        if (mapped == playerId)
            return false;

        ArrayBufferWriter<byte> buffer = new((int)seq.Slice(prefixStart, suffixEnd).Length + 8);
        MessagePackWriter writer = new(buffer);
        writer.WriteArrayHeader(count);
        WriteRawSequence(ref writer, seq.Slice(prefixStart, prefixEnd));
        BigWorldXRpc.WriteInt(ref writer, mapped);
        if (count > 10)
            WriteRawSequence(ref writer, seq.Slice(suffixStart, suffixEnd));
        writer.Flush();
        updated = buffer.WrittenMemory.ToArray();
        return true;
    }

    private static bool TryRewriteActorReplicateListPlayerIds(
        byte[] payload,
        Func<byte, int, int> mapPlayerId,
        out byte[] rewritten)
    {
        rewritten = payload;
        ReadOnlySequence<byte> seq = new(payload);
        MessagePackReader reader = new(seq);
        int outerCount = reader.ReadArrayHeader();
        if (outerCount < 1 || reader.TryReadNil())
            return false;

        int innerCount = reader.ReadArrayHeader();
        if (innerCount <= 0 || innerCount > payload.Length - reader.Consumed)
            return false;

        var items = new List<byte[]>(Math.Min(innerCount, 64));
        bool anyChanged = false;
        for (int i = 0; i < innerCount; i++)
        {
            SequencePosition itemStart = reader.Position;
            if (reader.TryReadNil())
            {
                items.Add(seq.Slice(itemStart, reader.Position).ToArray());
                continue;
            }
            if (TryRewriteActorReplicateFromReader(seq, ref reader, mapPlayerId, out byte[] updated))
            {
                items.Add(updated);
                anyChanged = true;
            }
            else
            {
                items.Add(seq.Slice(itemStart, reader.Position).ToArray());
            }
        }

        if (!anyChanged)
            return false;

        SequencePosition trailingStart = reader.Position;
        for (int i = 1; i < outerCount; i++)
            reader.Skip();
        SequencePosition trailingEnd = reader.Position;

        ArrayBufferWriter<byte> buffer = new(payload.Length + 16);
        MessagePackWriter writer = new(buffer);
        writer.WriteArrayHeader(outerCount);
        writer.WriteArrayHeader(items.Count);
        foreach (byte[] item in items)
            writer.WriteRaw(item);
        if (outerCount > 1)
            WriteRawSequence(ref writer, seq.Slice(trailingStart, trailingEnd));
        writer.Flush();
        rewritten = buffer.WrittenMemory.ToArray();
        return true;
    }

    private static bool TryRewriteEmojiSendPlayerId(
        byte[] payload,
        Func<byte, int, int> mapPlayerId,
        out byte[] rewritten)
    {
        rewritten = payload;
        ReadOnlySequence<byte> seq = new(payload);
        MessagePackReader reader = new(seq);
        int count = reader.ReadArrayHeader();
        if (count < 6)
            return false;

        SequencePosition nameStart = reader.Position;
        string? rpcName = reader.ReadString();
        if (!string.Equals(rpcName, "RpcGameplayEmojiSend", StringComparison.Ordinal))
            return false;
        SequencePosition nameEnd = reader.Position;

        byte[] content = ReadBinOrEmpty(ref reader);
        if (content.Length == 0)
            return false;

        SequencePosition tailStart = reader.Position;
        byte ctrlId = ReadByteClamped(ref reader); // [2] ControllerId
        for (int i = 3; i < count; i++)
            reader.Skip();
        SequencePosition tailEnd = reader.Position;

        ReadOnlySequence<byte> contentSeq = new(content);
        MessagePackReader cr = new(contentSeq);
        int cCount = cr.ReadArrayHeader();
        if (cCount < 2)
            return false;
        SequencePosition c0Start = cr.Position;
        cr.Skip(); // [0] EmojiId
        SequencePosition c0End = cr.Position;
        int playerId = ReadInt32Safe(ref cr); // [1] PlayerId
        SequencePosition cTailStart = cr.Position;
        for (int i = 2; i < cCount; i++)
            cr.Skip();
        SequencePosition cTailEnd = cr.Position;

        if (playerId == 0)
            return false;
        int mapped = mapPlayerId(ctrlId, playerId);
        if (mapped == playerId)
            return false;

        ArrayBufferWriter<byte> contentBuf = new(content.Length + 8);
        MessagePackWriter cw = new(contentBuf);
        cw.WriteArrayHeader(cCount);
        WriteRawSequence(ref cw, contentSeq.Slice(c0Start, c0End));
        BigWorldXRpc.WriteInt(ref cw, mapped);
        if (cCount > 2)
            WriteRawSequence(ref cw, contentSeq.Slice(cTailStart, cTailEnd));
        cw.Flush();

        ArrayBufferWriter<byte> outerBuf = new(payload.Length + 8);
        MessagePackWriter ow = new(outerBuf);
        ow.WriteArrayHeader(count);
        WriteRawSequence(ref ow, seq.Slice(nameStart, nameEnd));
        ow.Write(contentBuf.WrittenSpan);
        WriteRawSequence(ref ow, seq.Slice(tailStart, tailEnd));
        ow.Flush();
        rewritten = outerBuf.WrittenMemory.ToArray();
        return true;
    }

    private static void WriteRawSequence(ref MessagePackWriter writer, ReadOnlySequence<byte> slice)
    {
        foreach (ReadOnlyMemory<byte> segment in slice)
            writer.WriteRaw(segment.Span);
    }
}
