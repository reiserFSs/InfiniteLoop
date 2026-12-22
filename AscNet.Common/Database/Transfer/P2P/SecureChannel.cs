using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace AscNet.Common.Database.Transfer.P2P
{
    public enum RecordType : byte
    {
        Close = 0x01,
        Abort = 0x02,
        Header = 0x10,
        Chunk = 0x11,
        End = 0x12,
        Ack = 0x13,
    }

    public readonly record struct Record(RecordType Type, byte[] Payload);

    /// <summary>
    /// An encrypted, authenticated connection between two devices that paired by QR code.
    /// <para>
    /// Handshake: both sides make a fresh P-256 key. The scanner (initiator) checks that the receiver's key matches the
    /// fingerprint in the QR, so a device on the same network cannot step in. Keys come from HKDF-SHA256 over the ECDH
    /// result and the QR's one-time secret, salted with a hash of both hello messages; each side then proves it holds the
    /// keys with an HMAC before any data moves. Knowing the QR is needed to pass, and the fresh keys mean a recording of
    /// the session cannot be decrypted later even by someone who saw the QR afterwards.
    /// </para>
    /// <para>
    /// Records: a 4-byte length (also authenticated) and AES-256-GCM ciphertext. Each direction has its own key and a
    /// counter in the nonce, and the reader expects the next counter, so dropped, replayed, reordered or altered records
    /// fail and end the connection.
    /// </para>
    /// </summary>
    public sealed class SecureChannel : IAsyncDisposable
    {
        public const int MaxPlaintext = 64 * 1024 + 1;
        public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

        private const byte ProtocolVersion = 1;
        private const int PublicKeyBytes = 65;
        private const int NonceBytes = 32;
        private const int TagBytes = 16;
        private const int MacBytes = 32;
        private const uint InitiatorToResponder = 1;
        private const uint ResponderToInitiator = 2;
        private static readonly byte[] Magic = "CRDL"u8.ToArray();
        private static readonly int ClientHelloBytes = Magic.Length + 1 + PublicKeyBytes + NonceBytes;
        private static readonly int ServerHelloBytes = PublicKeyBytes + NonceBytes + MacBytes;

        private readonly Stream stream;
        private readonly AesGcm sendCipher;
        private readonly AesGcm receiveCipher;
        private readonly uint sendDirection;
        private readonly uint receiveDirection;
        private readonly SemaphoreSlim sendLock = new(1, 1);
        private readonly SemaphoreSlim receiveLock = new(1, 1);
        private ulong sendCounter;
        private ulong receiveCounter;
        private bool broken;

        public bool IsInitiator { get; }

        private SecureChannel(Stream stream, byte[] sendKey, byte[] receiveKey, bool initiator)
        {
            this.stream = stream;
            sendCipher = new AesGcm(sendKey, TagBytes);
            receiveCipher = new AesGcm(receiveKey, TagBytes);
            IsInitiator = initiator;
            sendDirection = initiator ? InitiatorToResponder : ResponderToInitiator;
            receiveDirection = initiator ? ResponderToInitiator : InitiatorToResponder;
            CryptographicOperations.ZeroMemory(sendKey);
            CryptographicOperations.ZeroMemory(receiveKey);
        }

        internal static byte[] ExportPublicKey(ECDiffieHellman key)
        {
            ECParameters p = key.ExportParameters(false);
            byte[] point = new byte[PublicKeyBytes];
            point[0] = 0x04;
            p.Q.X!.CopyTo(point, 1);
            p.Q.Y!.CopyTo(point, 33);
            return point;
        }

        private static ECDiffieHellmanPublicKey ImportPublicKey(byte[] point)
        {
            if (point.Length != PublicKeyBytes || point[0] != 0x04)
                throw new P2PException("The other device sent a malformed key.");
            try
            {
                using ECDiffieHellman peer = ECDiffieHellman.Create(new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    Q = new ECPoint { X = point[1..33], Y = point[33..] },
                });
                return peer.PublicKey;
            }
            catch (CryptographicException e)
            {
                throw new P2PException("The other device sent a malformed key.", e);
            }
        }

        /// <summary>The scanning device's side: connect to the address from the code, then call this.</summary>
        public static async Task<SecureChannel> ConnectAsync(Stream stream, PairingCode code, CancellationToken ct = default)
        {
            if (code.IsExpired(DateTimeOffset.UtcNow))
                throw new P2PException("The pairing code has expired; show a new one.");
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(HandshakeTimeout);
            using ECDiffieHellman key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            byte[] clientHello = new byte[ClientHelloBytes];
            Magic.CopyTo(clientHello, 0);
            clientHello[Magic.Length] = ProtocolVersion;
            ExportPublicKey(key).CopyTo(clientHello, Magic.Length + 1);
            RandomNumberGenerator.Fill(clientHello.AsSpan(Magic.Length + 1 + PublicKeyBytes));

            return await Guard(async () =>
            {
                await stream.WriteAsync(clientHello, timeout.Token);
                await stream.FlushAsync(timeout.Token);
                byte[] serverHello = new byte[ServerHelloBytes];
                await stream.ReadExactlyAsync(serverHello, timeout.Token);
                byte[] peerPoint = serverHello[..PublicKeyBytes];
                if (!CryptographicOperations.FixedTimeEquals(PairingCode.Fingerprint(peerPoint), code.KeyFingerprint.Span))
                    throw new P2PException("This device is not the one whose code was scanned.");

                Keys keys = DeriveKeys(key, peerPoint, code.Secret.Span, clientHello, serverHello.AsSpan(0, PublicKeyBytes + NonceBytes));
                try
                {
                    byte[] expected = HMACSHA256.HashData(keys.ResponderConfirm, Concat(keys.Transcript, "responder"u8));
                    if (!CryptographicOperations.FixedTimeEquals(expected, serverHello.AsSpan(PublicKeyBytes + NonceBytes)))
                        throw new P2PException("Pairing failed: the code does not match (scan the code again).");
                    byte[] confirm = HMACSHA256.HashData(keys.InitiatorConfirm, Concat(keys.Transcript, "initiator"u8));
                    await stream.WriteAsync(confirm, timeout.Token);
                    await stream.FlushAsync(timeout.Token);
                    return new SecureChannel(stream, keys.InitiatorToResponder, keys.ResponderToInitiator, initiator: true);
                }
                finally
                {
                    keys.Clear();
                }
            }, timeout, ct);
        }

        /// <summary>The receiving device's side: call this for the one connection accepted while the QR was shown.</summary>
        public static async Task<SecureChannel> AcceptAsync(Stream stream, PairingOffer offer, CancellationToken ct = default)
        {
            if (offer.Code.IsExpired(DateTimeOffset.UtcNow))
                throw new P2PException("The pairing code has expired; show a new one.");
            if (offer.IsUsed)
                throw new P2PException("This pairing code was already used; show a new one.");
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(HandshakeTimeout);

            return await Guard(async () =>
            {
                byte[] clientHello = new byte[ClientHelloBytes];
                await stream.ReadExactlyAsync(clientHello, timeout.Token);
                if (!clientHello.AsSpan(0, Magic.Length).SequenceEqual(Magic))
                    throw new P2PException("The other device is not running Cradle sharing.");
                if (clientHello[Magic.Length] != ProtocolVersion)
                    throw new P2PException("The other device uses another sharing version; update both devices.");
                byte[] peerPoint = clientHello[(Magic.Length + 1)..(Magic.Length + 1 + PublicKeyBytes)];

                byte[] serverHello = new byte[ServerHelloBytes];
                offer.PublicKey.CopyTo(serverHello, 0);
                RandomNumberGenerator.Fill(serverHello.AsSpan(PublicKeyBytes, NonceBytes));
                Keys keys = DeriveKeys(offer.Key, peerPoint, offer.Code.Secret.Span, clientHello, serverHello.AsSpan(0, PublicKeyBytes + NonceBytes));
                try
                {
                    HMACSHA256.HashData(keys.ResponderConfirm, Concat(keys.Transcript, "responder"u8))
                        .CopyTo(serverHello, PublicKeyBytes + NonceBytes);
                    await stream.WriteAsync(serverHello, timeout.Token);
                    await stream.FlushAsync(timeout.Token);
                    byte[] confirm = new byte[MacBytes];
                    await stream.ReadExactlyAsync(confirm, timeout.Token);
                    byte[] expected = HMACSHA256.HashData(keys.InitiatorConfirm, Concat(keys.Transcript, "initiator"u8));
                    if (!CryptographicOperations.FixedTimeEquals(expected, confirm))
                        throw new P2PException("Pairing failed: the other device does not have this code.");
                    // Spent only now that the other side proved it has the code.
                    if (!offer.TryUse())
                        throw new P2PException("This pairing code was already used; show a new one.");
                    return new SecureChannel(stream, keys.ResponderToInitiator, keys.InitiatorToResponder, initiator: false);
                }
                finally
                {
                    keys.Clear();
                }
            }, timeout, ct);
        }

        private static async Task<T> Guard<T>(Func<Task<T>> body, CancellationTokenSource timeout, CancellationToken outer)
        {
            try
            {
                return await body();
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !outer.IsCancellationRequested)
            {
                throw new P2PException("Pairing timed out.");
            }
            catch (EndOfStreamException e)
            {
                throw new P2PException("The other device closed the connection during pairing.", e);
            }
            catch (IOException e)
            {
                throw new P2PException("The connection failed during pairing.", e);
            }
        }

        private sealed class Keys
        {
            public required byte[] Transcript;
            public required byte[] InitiatorToResponder;
            public required byte[] ResponderToInitiator;
            public required byte[] InitiatorConfirm;
            public required byte[] ResponderConfirm;

            public void Clear()
            {
                CryptographicOperations.ZeroMemory(InitiatorConfirm);
                CryptographicOperations.ZeroMemory(ResponderConfirm);
            }
        }

        private static Keys DeriveKeys(ECDiffieHellman own, byte[] peerPoint, ReadOnlySpan<byte> secret, byte[] clientHello, ReadOnlySpan<byte> serverHelloBody)
        {
            using ECDiffieHellmanPublicKey peer = ImportPublicKey(peerPoint);
            byte[] shared;
            try
            {
                shared = own.DeriveRawSecretAgreement(peer);
            }
            catch (CryptographicException e)
            {
                throw new P2PException("The other device sent a malformed key.", e);
            }
            byte[] transcript = SHA256.HashData(Concat(clientHello, serverHelloBody));
            byte[] ikm = Concat(shared, secret);
            byte[] prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, transcript);
            CryptographicOperations.ZeroMemory(shared);
            CryptographicOperations.ZeroMemory(ikm);
            byte[] Expand(string label) => HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, Encoding.ASCII.GetBytes("cradle-p2p v1 " + label));
            Keys keys = new()
            {
                Transcript = transcript,
                InitiatorToResponder = Expand("i2r key"),
                ResponderToInitiator = Expand("r2i key"),
                InitiatorConfirm = Expand("i confirm"),
                ResponderConfirm = Expand("r confirm"),
            };
            CryptographicOperations.ZeroMemory(prk);
            return keys;
        }

        private static byte[] Concat(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
        {
            byte[] result = new byte[a.Length + b.Length];
            a.CopyTo(result);
            b.CopyTo(result.AsSpan(a.Length));
            return result;
        }

        private static byte[] Nonce(uint direction, ulong counter)
        {
            byte[] nonce = new byte[12];
            BinaryPrimitives.WriteUInt32BigEndian(nonce, direction);
            BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), counter);
            return nonce;
        }

        public async Task SendAsync(RecordType type, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
        {
            if (payload.Length + 1 > MaxPlaintext)
                throw new ArgumentException("Record too large.", nameof(payload));
            await sendLock.WaitAsync(ct);
            try
            {
                ThrowIfBroken();
                if (sendCounter == ulong.MaxValue)
                    throw Break("The connection has sent too many records.");
                int length = payload.Length + 1 + TagBytes;
                byte[] frame = new byte[4 + length];
                BinaryPrimitives.WriteInt32BigEndian(frame, length);
                byte[] plain = new byte[payload.Length + 1];
                plain[0] = (byte)type;
                payload.Span.CopyTo(plain.AsSpan(1));
                sendCipher.Encrypt(Nonce(sendDirection, sendCounter), plain,
                    frame.AsSpan(4, plain.Length), frame.AsSpan(4 + plain.Length, TagBytes), frame.AsSpan(0, 4));
                sendCounter++;
                // One write per frame keeps frames whole on the wire.
                await stream.WriteAsync(frame, ct);
                await stream.FlushAsync(ct);
            }
            catch (OperationCanceledException)
            {
                // A frame may be half written; the counters no longer match what the other side has.
                broken = true;
                throw;
            }
            catch (IOException e)
            {
                throw Break("The connection was lost.", e);
            }
            finally
            {
                sendLock.Release();
            }
        }

        public async Task<Record> ReceiveAsync(CancellationToken ct = default)
        {
            await receiveLock.WaitAsync(ct);
            try
            {
                ThrowIfBroken();
                byte[] header = new byte[4];
                await stream.ReadExactlyAsync(header, ct);
                int length = BinaryPrimitives.ReadInt32BigEndian(header);
                if (length < 1 + TagBytes || length > MaxPlaintext + TagBytes)
                    throw Break("The other device sent an invalid record.");
                byte[] body = new byte[length];
                await stream.ReadExactlyAsync(body, ct);
                byte[] plain = new byte[length - TagBytes];
                try
                {
                    receiveCipher.Decrypt(Nonce(receiveDirection, receiveCounter), body.AsSpan(0, plain.Length),
                        body.AsSpan(plain.Length), plain, header);
                }
                catch (CryptographicException e)
                {
                    throw Break("A record failed its integrity check; the transfer was stopped.", e);
                }
                if (receiveCounter == ulong.MaxValue)
                    throw Break("The connection has received too many records.");
                receiveCounter++;
                RecordType type = (RecordType)plain[0];
                if (!Enum.IsDefined(type))
                    throw Break("The other device sent an unknown record.");
                return new Record(type, plain[1..]);
            }
            catch (OperationCanceledException)
            {
                // A frame may be half read; nothing after it can be read in step any more.
                broken = true;
                throw;
            }
            catch (EndOfStreamException e)
            {
                throw Break("The other device closed the connection.", e);
            }
            catch (IOException e)
            {
                throw Break("The connection was lost.", e);
            }
            finally
            {
                receiveLock.Release();
            }
        }

        private void ThrowIfBroken()
        {
            if (broken)
                throw new P2PException("The connection is closed.");
        }

        private P2PException Break(string message, Exception? inner = null)
        {
            broken = true;
            return inner is null ? new P2PException(message) : new P2PException(message, inner);
        }

        /// <summary>Tells the other side we are done (best effort) and closes the underlying stream.</summary>
        public async ValueTask DisposeAsync()
        {
            if (!broken)
            {
                try
                {
                    using CancellationTokenSource quick = new(TimeSpan.FromSeconds(2));
                    await SendAsync(RecordType.Close, ReadOnlyMemory<byte>.Empty, quick.Token);
                }
                catch (Exception e) when (e is P2PException or OperationCanceledException or ObjectDisposedException or IOException or NotSupportedException)
                {
                }
            }
            broken = true;
            sendCipher.Dispose();
            receiveCipher.Dispose();
            await stream.DisposeAsync();
        }
    }
}
