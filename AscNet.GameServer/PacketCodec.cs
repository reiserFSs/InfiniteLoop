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

    private sealed class PooledFrameBufferWriter : IBufferWriter<byte>, IDisposable
    {
        private byte[]? buffer;
        private int written;

        public PooledFrameBufferWriter(int initialCapacity)
        {
            buffer = ArrayPool<byte>.Shared.Rent(Math.Max(initialCapacity, sizeof(int) + 64));
            written = sizeof(int);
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
            detachedBuffer = buffer ?? throw new ObjectDisposedException(nameof(PooledFrameBufferWriter));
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
            byte[] current = buffer ?? throw new ObjectDisposedException(nameof(PooledFrameBufferWriter));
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
        using PooledFrameBufferWriter writer = new(initialCapacity);
        MessagePackSerializer.Serialize(writer, packet, encrypted ? OutboundOptions : PlaintextOutboundOptions);
        writer.Detach(out byte[] buffer, out int totalLength);
        int bodyLength = totalLength - sizeof(int);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, sizeof(int)), bodyLength);
        if (encrypted) Crypto.HaruCrypt.Encrypt(buffer, sizeof(int), bodyLength);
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
        if (encrypted) Crypto.HaruCrypt.Decrypt(body);
        return MessagePackSerializer.Deserialize<Packet>(body, options ?? Packet.InboundOptions);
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
