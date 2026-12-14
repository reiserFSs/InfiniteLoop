using System.Buffers;
using System.Buffers.Binary;
using System.Net.Sockets;
using AscNet.Common.Util;
using MessagePack;

namespace AscNet.GameServer;

public static class PacketCodec
{
    public const int MaxFrameLength = 1 << 22;
    private static readonly MessagePackSerializerOptions OutboundOptions = MessagePackSerializerOptions.Standard.WithCompression(MessagePackCompression.Lz4Block);
    // Native Dorm frames contain ordinary MessagePack, without Haru encryption or LZ4.
    private static readonly MessagePackSerializerOptions PlaintextOutboundOptions = MessagePackSerializerOptions.Standard.WithCompression(MessagePackCompression.None);

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? TlsPayloadWriter;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? TlsEnvelopeWriter;

    private static ArrayBufferWriter<byte> GetTlsWriter(ref ArrayBufferWriter<byte>? field, int minCap = 4096)
    {
        ArrayBufferWriter<byte>? w = field;
        if (w is null)
        {
            w = new ArrayBufferWriter<byte>(minCap);
            field = w;
        }
        else
        {
            w.ResetWrittenCount();
        }
        return w;
    }

    [MessagePackObject(false)]
    public struct PooledPacketView
    {
        [Key(0)]
        public int No;

        [Key(1)]
        public Packet.ContentType Type;

        [Key(2)]
        public ReadOnlyMemory<byte> Content;
    }

    internal static (byte[] Buffer, int Length) SerializePushEnvelopePooled<T>(string name, T payload, out int payloadLength)
    {
        ArrayBufferWriter<byte> payloadWriter = GetTlsWriter(ref TlsPayloadWriter);
        try
        {
            MessagePackSerializer.Serialize(payloadWriter, payload);
            ReadOnlySpan<byte> payloadSpan = payloadWriter.WrittenSpan;
            payloadLength = payloadSpan.Length;
            return BuildPushEnvelopePooled(name, payloadSpan);
        }
        finally
        {
            if (payloadWriter.Capacity > 256 * 1024)
                TlsPayloadWriter = null;
        }
    }

    internal static (byte[] Buffer, int Length) SerializePushEnvelopePooled(string name, ReadOnlySpan<byte> payloadSpan) =>
        BuildPushEnvelopePooled(name, payloadSpan);

    private static (byte[] Buffer, int Length) BuildPushEnvelopePooled(string name, ReadOnlySpan<byte> payloadSpan)
    {
        ArrayBufferWriter<byte> envWriter = GetTlsWriter(ref TlsEnvelopeWriter);
        try
        {
            MessagePackWriter mp = new(envWriter);
            mp.WriteArrayHeader(2);
            mp.Write(name);
            mp.Write(payloadSpan);
            mp.Flush();
            ReadOnlySpan<byte> written = envWriter.WrittenSpan;
            int len = written.Length;
            byte[] pooled = ArrayPool<byte>.Shared.Rent(len);
            written.CopyTo(pooled);
            return (pooled, len);
        }
        finally
        {
            if (envWriter.Capacity > 256 * 1024)
                TlsEnvelopeWriter = null;
        }
    }

    internal static (byte[] Buffer, int Length) SerializeResponseEnvelopePooled<T>(int id, string name, T payload, out int payloadLength)
    {
        ArrayBufferWriter<byte> payloadWriter = GetTlsWriter(ref TlsPayloadWriter);
        try
        {
            MessagePackSerializer.Serialize(payloadWriter, payload);
            ReadOnlySpan<byte> payloadSpan = payloadWriter.WrittenSpan;
            payloadLength = payloadSpan.Length;
            return BuildResponseEnvelopePooled(id, name, payloadSpan);
        }
        finally
        {
            if (payloadWriter.Capacity > 256 * 1024)
                TlsPayloadWriter = null;
        }
    }

    internal static (byte[] Buffer, int Length) SerializeResponseEnvelopePooled(int id, string name, ReadOnlySpan<byte> payloadSpan) =>
        BuildResponseEnvelopePooled(id, name, payloadSpan);

    private static (byte[] Buffer, int Length) BuildResponseEnvelopePooled(int id, string name, ReadOnlySpan<byte> payloadSpan)
    {
        ArrayBufferWriter<byte> envWriter = GetTlsWriter(ref TlsEnvelopeWriter);
        try
        {
            MessagePackWriter mp = new(envWriter);
            mp.WriteArrayHeader(3);
            mp.Write(id);
            mp.Write(name);
            mp.Write(payloadSpan);
            mp.Flush();
            ReadOnlySpan<byte> written = envWriter.WrittenSpan;
            int len = written.Length;
            byte[] pooled = ArrayPool<byte>.Shared.Rent(len);
            written.CopyTo(pooled);
            return (pooled, len);
        }
        finally
        {
            if (envWriter.Capacity > 256 * 1024)
                TlsEnvelopeWriter = null;
        }
    }

    /// <summary>
    /// Serializes a Push envelope [name, bin(payload)] in one pooled pass, returning the outer Packet.Content byte[]
    /// without allocating a Packet.Push object or intermediate payload byte[] unless caller requests payloadBytes.
    /// </summary>
    internal static byte[] SerializePushEnvelope<T>(string name, T payload, out int payloadLength)
    {
        ArrayBufferWriter<byte> payloadWriter = GetTlsWriter(ref TlsPayloadWriter);
        try
        {
            MessagePackSerializer.Serialize(payloadWriter, payload);
            ReadOnlySpan<byte> payloadSpan = payloadWriter.WrittenSpan;
            payloadLength = payloadSpan.Length;
            return BuildPushEnvelopeBytes(name, payloadSpan);
        }
        finally
        {
            // Avoid retaining huge buffers indefinitely on thread-pool threads.
            if (payloadWriter.Capacity > 256 * 1024)
                TlsPayloadWriter = null;
        }
    }

    internal static byte[] SerializePushEnvelope(string name, ReadOnlySpan<byte> payloadSpan) =>
        BuildPushEnvelopeBytes(name, payloadSpan);

    private static byte[] BuildPushEnvelopeBytes(string name, ReadOnlySpan<byte> payloadSpan)
    {
        ArrayBufferWriter<byte> envWriter = GetTlsWriter(ref TlsEnvelopeWriter);
        try
        {
            MessagePackWriter mp = new(envWriter);
            mp.WriteArrayHeader(2);
            mp.Write(name);
            mp.Write(payloadSpan);
            mp.Flush();
            return envWriter.WrittenSpan.ToArray();
        }
        finally
        {
            if (envWriter.Capacity > 256 * 1024)
                TlsEnvelopeWriter = null;
        }
    }

    internal static byte[] SerializeResponseEnvelope<T>(int id, string name, T payload, out int payloadLength)
    {
        ArrayBufferWriter<byte> payloadWriter = GetTlsWriter(ref TlsPayloadWriter);
        try
        {
            MessagePackSerializer.Serialize(payloadWriter, payload);
            ReadOnlySpan<byte> payloadSpan = payloadWriter.WrittenSpan;
            payloadLength = payloadSpan.Length;
            return BuildResponseEnvelopeBytes(id, name, payloadSpan);
        }
        finally
        {
            if (payloadWriter.Capacity > 256 * 1024)
                TlsPayloadWriter = null;
        }
    }

    internal static byte[] SerializeResponseEnvelope(int id, string name, ReadOnlySpan<byte> payloadSpan) =>
        BuildResponseEnvelopeBytes(id, name, payloadSpan);

    private static byte[] BuildResponseEnvelopeBytes(int id, string name, ReadOnlySpan<byte> payloadSpan)
    {
        ArrayBufferWriter<byte> envWriter = GetTlsWriter(ref TlsEnvelopeWriter);
        try
        {
            MessagePackWriter mp = new(envWriter);
            mp.WriteArrayHeader(3);
            mp.Write(id);
            mp.Write(name);
            mp.Write(payloadSpan);
            mp.Flush();
            return envWriter.WrittenSpan.ToArray();
        }
        finally
        {
            if (envWriter.Capacity > 256 * 1024)
                TlsEnvelopeWriter = null;
        }
    }

    internal readonly struct EncodedFrame : IDisposable
    {
        private readonly byte[]? buffer;
        private readonly int length;

        internal EncodedFrame(byte[] buffer, int length)
        {
            this.buffer = buffer;
            this.length = length;
        }

        public ReadOnlyMemory<byte> Memory => buffer is null ? ReadOnlyMemory<byte>.Empty : buffer.AsMemory(0, length);

        public void Dispose()
        {
            if (buffer is not null)
                ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal sealed class ReusableFrameBufferWriter : IBufferWriter<byte>, IDisposable
    {
        private byte[]? buffer;
        private int written;

        public ReusableFrameBufferWriter(int initialCapacity = 16384)
        {
            buffer = ArrayPool<byte>.Shared.Rent(Math.Max(initialCapacity, sizeof(int) + 64));
        }

        public int WrittenCount => written;

        public ReadOnlyMemory<byte> WrittenMemory => buffer is null ? ReadOnlyMemory<byte>.Empty : buffer.AsMemory(0, written);

        public void Reset()
        {
            if (buffer is not null && buffer.Length > 512 * 1024)
            {
                ArrayPool<byte>.Shared.Return(buffer);
                buffer = ArrayPool<byte>.Shared.Rent(16384);
            }
            written = 0;
        }

        public int BeginFrame()
        {
            EnsureCapacity(sizeof(int) + 64);
            int frameStart = written;
            written += sizeof(int);
            return frameStart;
        }

        public void EndFrame(int frameStart, bool encrypted)
        {
            int bodyLength = written - frameStart - sizeof(int);
            if (bodyLength < 1 || bodyLength > MaxFrameLength)
                throw new InvalidDataException($"Outbound frame length {bodyLength} exceeds maximum {MaxFrameLength}.");
            Span<byte> frameSpan = buffer!.AsSpan(frameStart, sizeof(int) + bodyLength);
            BinaryPrimitives.WriteInt32LittleEndian(frameSpan[..sizeof(int)], bodyLength);
            if (encrypted)
                Crypto.HaruCrypt.Encrypt(frameSpan[sizeof(int)..]);
        }

        public void AppendPacket(Packet packet, bool encrypted)
        {
            int frameStart = BeginFrame();
            MessagePackSerializerOptions opts = encrypted ? OutboundOptions : PlaintextOutboundOptions;
            if (packet.ContentLength >= 0)
            {
                PooledPacketView view = new()
                {
                    No = packet.No,
                    Type = packet.Type,
                    Content = packet.Content.AsMemory(0, packet.ContentLength)
                };
                MessagePackSerializer.Serialize(this, view, opts);
            }
            else
            {
                MessagePackSerializer.Serialize(this, packet, opts);
            }
            EndFrame(frameStart, encrypted);
        }

        public void Advance(int count)
        {
            if (count < 0 || buffer is null || written + count > buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(count));
            written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return buffer!.AsMemory(written);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return buffer!.AsSpan(written);
        }

        public void Detach(out byte[] detachedBuffer, out int totalLength)
        {
            detachedBuffer = buffer ?? throw new ObjectDisposedException(nameof(ReusableFrameBufferWriter));
            totalLength = written;
            buffer = null;
        }

        public void Dispose()
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
                buffer = null;
            }
        }

        private void EnsureCapacity(int sizeHint)
        {
            byte[] current = buffer ?? throw new ObjectDisposedException(nameof(ReusableFrameBufferWriter));
            int needed = Math.Max(sizeHint, 1);
            if (current.Length - written >= needed)
                return;

            int required = checked(written + needed);
            int nextSize = current.Length;
            while (nextSize < required)
                nextSize = nextSize <= int.MaxValue / 2 ? nextSize << 1 : required;

            byte[] next = ArrayPool<byte>.Shared.Rent(nextSize);
            Buffer.BlockCopy(current, 0, next, 0, written);
            ArrayPool<byte>.Shared.Return(current);
            buffer = next;
        }
    }

    internal static EncodedFrame EncodePooled(Packet packet, bool encrypted = true)
    {
        int initialCapacity = Math.Max(256, checked((packet.Content?.Length ?? 0) + 64));
        using ReusableFrameBufferWriter writer = new(initialCapacity);
        writer.AppendPacket(packet, encrypted);
        writer.Detach(out byte[] buffer, out int totalLength);
        return new EncodedFrame(buffer, totalLength);
    }

    public static byte[] Encode(Packet packet, bool encrypted = true)
    {
        using EncodedFrame frame = EncodePooled(packet, encrypted);
        return frame.Memory.ToArray();
    }

    // The caller owns the buffer; encrypted transport decrypts it in place.
    public static Packet Decode(byte[] body, MessagePackSerializerOptions? options = null, bool encrypted = true)
    {
        ValidateLength(body.Length);
        if (encrypted) Crypto.HaruCrypt.Decrypt(body.AsSpan());
        return MessagePackSerializer.Deserialize<Packet>(body, options ?? Packet.InboundOptions)
            ?? throw new InvalidDataException("Decoded packet is null.");
    }

    // Zero-copy slice decode: decrypts buffer[offset..offset+length] in place and deserializes without copying.
    internal static Packet DecodeSlice(byte[] buffer, int offset, int length, MessagePackSerializerOptions? options = null, bool encrypted = true)
    {
        ValidateLength(length);
        if (encrypted) Crypto.HaruCrypt.Decrypt(buffer.AsSpan(offset, length));
        return MessagePackSerializer.Deserialize<Packet>(new ReadOnlyMemory<byte>(buffer, offset, length), options ?? Packet.InboundOptions)
            ?? throw new InvalidDataException("Decoded packet is null.");
    }

    public static int ReadLength(ReadOnlySpan<byte> header)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        ValidateLength(length);
        return length;
    }

    private static void ValidateLength(int length)
    {
        if (length < 1 || length > MaxFrameLength)
            throw new InvalidDataException($"Invalid packet length {length}.");
    }

    public static async Task<Packet?> ReadAsync(NetworkStream stream, CancellationToken cancellationToken,
        int maxFrameLength = MaxFrameLength, MessagePackSerializerOptions? options = null, bool encrypted = true)
    {
        byte[] header = new byte[sizeof(int)];
        int first = await stream.ReadAsync(header, cancellationToken);
        if (first == 0) return null;
        await stream.ReadExactlyAsync(header.AsMemory(first), cancellationToken);
        int length = ReadLength(header);
        if (length > maxFrameLength) throw new InvalidDataException("Packet exceeds connection frame limit.");
        byte[] body = GC.AllocateUninitializedArray<byte>(length);
        await stream.ReadExactlyAsync(body, cancellationToken);
        return Decode(body, options, encrypted);
    }
}
