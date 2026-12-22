using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace AscNet.Common.Database.Transfer.P2P
{
    public sealed class P2PException : Exception
    {
        public P2PException(string message) : base(message) { }
        public P2PException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// What the QR code shown by the receiving device carries: where to connect, a one-time secret, and the fingerprint of
    /// the key the receiver will use, so the scanner talks only to the device whose screen it scanned.
    /// Text form: <c>cradle-pair:v1:</c> followed by base64url (no padding) of a small binary record.
    /// </summary>
    public sealed class PairingCode
    {
        public const string Prefix = "cradle-pair:v1:";
        public const byte Version = 1;
        public const int SecretBytes = 32;
        public const int FingerprintBytes = 32;
        public const int MaxAddresses = 8;
        public const int MaxNameBytes = 64;
        public const int MaxPlatformBytes = 16;
        public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(5);
        public static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(10);

        public string DeviceName { get; }
        public string Platform { get; }
        public IReadOnlyList<IPAddress> Addresses { get; }
        public int Port { get; }
        public DateTimeOffset ExpiresUtc { get; }
        public ReadOnlyMemory<byte> Secret { get; }
        public ReadOnlyMemory<byte> KeyFingerprint { get; }

        public PairingCode(string deviceName, string platform, IReadOnlyList<IPAddress> addresses, int port,
            DateTimeOffset expiresUtc, ReadOnlyMemory<byte> secret, ReadOnlyMemory<byte> keyFingerprint)
        {
            if (!IsValidLabel(deviceName, MaxNameBytes) || !IsValidLabel(platform, MaxPlatformBytes))
                throw new P2PException("Invalid device name or platform.");
            if (addresses.Count is 0 or > MaxAddresses || addresses.Any(a => !IsLocalNetwork(a)))
                throw new P2PException("Invalid addresses: a pairing code names only addresses on the local network.");
            if (port is < 1 or > 65535)
                throw new P2PException("Invalid port.");
            if (secret.Length != SecretBytes || keyFingerprint.Length != FingerprintBytes)
                throw new P2PException("Invalid secret or fingerprint.");
            DeviceName = deviceName;
            Platform = platform;
            Addresses = addresses.ToArray();
            Port = port;
            ExpiresUtc = DateTimeOffset.FromUnixTimeSeconds(expiresUtc.ToUnixTimeSeconds());
            Secret = secret.ToArray();
            KeyFingerprint = keyFingerprint.ToArray();
        }

        /// <summary>
        /// A name shown to the user: no control or format characters (a right-to-left override could make "evil" read as
        /// another name), no line breaks, no lone surrogates.
        /// </summary>
        public static bool IsValidLabel(string? value, int maxBytes)
        {
            if (string.IsNullOrEmpty(value) || value.Trim().Length == 0)
                return false;
            try
            {
                if (new UTF8Encoding(false, throwOnInvalidBytes: true).GetByteCount(value) > maxBytes)
                    return false;
            }
            catch (EncoderFallbackException)
            {
                return false;
            }
            foreach (char c in value)
            {
                switch (char.GetUnicodeCategory(c))
                {
                    case System.Globalization.UnicodeCategory.Control:
                    case System.Globalization.UnicodeCategory.Format:
                    case System.Globalization.UnicodeCategory.LineSeparator:
                    case System.Globalization.UnicodeCategory.ParagraphSeparator:
                    case System.Globalization.UnicodeCategory.PrivateUse:
                    case System.Globalization.UnicodeCategory.OtherNotAssigned:
                        return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Private, link-local and loopback addresses only. Scanning a code must never send this device's save to a host on
        /// the internet, whatever the code says.
        /// </summary>
        public static bool IsLocalNetwork(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = address.GetAddressBytes();
                return b[0] == 10
                    || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    || (b[0] == 192 && b[1] == 168)
                    || (b[0] == 169 && b[1] == 254)
                    || b[0] == 127;
            }
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                byte[] b = address.GetAddressBytes();
                return IPAddress.IPv6Loopback.Equals(address)
                    || (b[0] & 0xFE) == 0xFC          // fc00::/7, unique local
                    || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80); // fe80::/10, link local
            }
            return false;
        }

        public static byte[] Fingerprint(ReadOnlySpan<byte> publicKey) => SHA256.HashData(publicKey);

        public bool IsExpired(DateTimeOffset now) => now >= ExpiresUtc;

        public string Encode()
        {
            using MemoryStream buffer = new();
            buffer.WriteByte(Version);
            Span<byte> scratch = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(scratch, ExpiresUtc.ToUnixTimeSeconds());
            buffer.Write(scratch);
            BinaryPrimitives.WriteUInt16BigEndian(scratch, (ushort)Port);
            buffer.Write(scratch[..2]);
            buffer.WriteByte((byte)Addresses.Count);
            foreach (IPAddress address in Addresses)
            {
                byte[] bytes = address.GetAddressBytes();
                buffer.WriteByte((byte)bytes.Length);
                buffer.Write(bytes);
            }
            buffer.Write(Secret.Span);
            buffer.Write(KeyFingerprint.Span);
            WriteLabel(buffer, Platform);
            WriteLabel(buffer, DeviceName);
            return Prefix + Base64Url(buffer.ToArray());
        }

        private static void WriteLabel(Stream buffer, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            buffer.WriteByte((byte)bytes.Length);
            buffer.Write(bytes);
        }

        public static PairingCode Parse(string text) => Parse(text, DateTimeOffset.UtcNow);

        /// <summary>Reads a scanned code. Anything malformed, expired or valid for implausibly long is refused.</summary>
        public static PairingCode Parse(string text, DateTimeOffset now)
        {
            if (text is null || text.Length > 1024 || !text.StartsWith(Prefix, StringComparison.Ordinal))
                throw new P2PException("This is not a Cradle pairing code.");
            byte[] data = FromBase64Url(text[Prefix.Length..]) ?? throw new P2PException("The pairing code is damaged.");
            int at = 0;
            ReadOnlySpan<byte> Take(int count)
            {
                if (count < 0 || at + count > data.Length)
                    throw new P2PException("The pairing code is damaged.");
                ReadOnlySpan<byte> part = data.AsSpan(at, count);
                at += count;
                return part;
            }
            if (Take(1)[0] != Version)
                throw new P2PException("The pairing code is from another version; update both devices.");
            DateTimeOffset expires = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(BinaryPrimitives.ReadInt64BigEndian(Take(8)), 0, 253402300799));
            int port = BinaryPrimitives.ReadUInt16BigEndian(Take(2));
            int count = Take(1)[0];
            if (count is 0 or > MaxAddresses)
                throw new P2PException("The pairing code is damaged.");
            List<IPAddress> addresses = new();
            for (int i = 0; i < count; i++)
            {
                int length = Take(1)[0];
                if (length is not (4 or 16))
                    throw new P2PException("The pairing code is damaged.");
                addresses.Add(new IPAddress(Take(length)));
            }
            byte[] secret = Take(SecretBytes).ToArray();
            byte[] fingerprint = Take(FingerprintBytes).ToArray();
            string platform = ReadLabel(Take(Take(1)[0]));
            string name = ReadLabel(Take(Take(1)[0]));
            if (at != data.Length)
                throw new P2PException("The pairing code is damaged.");
            if (now >= expires)
                throw new P2PException("The pairing code has expired; show a new one.");
            if (expires - now > MaxLifetime)
                throw new P2PException("The pairing code is not valid (check both devices' clocks).");
            try
            {
                return new PairingCode(name, platform, addresses, port, expires, secret, fingerprint);
            }
            catch (P2PException)
            {
                throw new P2PException("The pairing code is damaged.");
            }
        }

        private static string ReadLabel(ReadOnlySpan<byte> bytes)
        {
            try
            {
                return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw new P2PException("The pairing code is damaged.");
            }
        }

        private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static byte[]? FromBase64Url(string text)
        {
            if (text.Length == 0 || text.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
                return null;
            string padded = text.Replace('-', '+').Replace('_', '/');
            padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => "!" };
            try
            {
                byte[] data = Convert.FromBase64String(padded);
                // Non-canonical encodings (stray bits in the last character) are refused too.
                return Base64Url(data) == text ? data : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }

    /// <summary>The receiving side's half of a pairing: the code it shows and the private key behind the fingerprint.</summary>
    public sealed class PairingOffer : IDisposable
    {
        private int used;

        public PairingCode Code { get; }
        internal ECDiffieHellman Key { get; }
        internal byte[] PublicKey { get; }

        private PairingOffer(PairingCode code, ECDiffieHellman key, byte[] publicKey)
        {
            Code = code;
            Key = key;
            PublicKey = publicKey;
        }

        public static PairingOffer Create(string deviceName, string platform, IReadOnlyList<IPAddress> addresses, int port,
            TimeSpan? lifetime = null, DateTimeOffset? now = null)
        {
            TimeSpan life = lifetime ?? PairingCode.DefaultLifetime;
            if (life <= TimeSpan.Zero || life > PairingCode.MaxLifetime)
                throw new ArgumentOutOfRangeException(nameof(lifetime));
            ECDiffieHellman key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            byte[] publicKey = SecureChannel.ExportPublicKey(key);
            PairingCode code = new(deviceName, platform, addresses, port, (now ?? DateTimeOffset.UtcNow) + life,
                RandomNumberGenerator.GetBytes(PairingCode.SecretBytes), PairingCode.Fingerprint(publicKey));
            return new PairingOffer(code, key, publicKey);
        }

        /// <summary>
        /// An offer admits one paired connection; a second scan of the same QR is refused. It is spent only by a connection
        /// that proved it has the code, so a device that merely connects first (a port scan) cannot use it up.
        /// </summary>
        internal bool TryUse() => Interlocked.Exchange(ref used, 1) == 0;

        public bool IsUsed => Volatile.Read(ref used) != 0;

        public void Dispose() => Key.Dispose();
    }
}
