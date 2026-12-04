using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace AscNet.Common.Util
{
    public static class PasswordHasher
    {
        public const string Scheme = "pbkdf2-sha256";
        public const int DefaultIterations = 100_000;
        public const int SaltSize = 16;
        public const int HashSize = 32;
        private const int MaxIterations = 10_000_000;

        // Wine/Proton's bcrypt.dll can fail BCryptDeriveKeyPBKDF2 with CryptographicException.
        private static volatile bool useManagedPbkdf2;

        public static string Hash(string password)
        {
            ArgumentNullException.ThrowIfNull(password);

            byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
            byte[] hash = DeriveKey(password, salt, DefaultIterations, HashSize);

            return string.Create(
                CultureInfo.InvariantCulture,
                $"{Scheme}${DefaultIterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");
        }

        public static bool IsHashed(string? stored)
        {
            return !string.IsNullOrEmpty(stored)
                && stored.StartsWith(Scheme + "$", StringComparison.Ordinal);
        }

        public static bool Verify(string password, string stored, out bool needsRehash)
        {
            needsRehash = false;
            if (password is null || string.IsNullOrEmpty(stored))
                return false;

            if (IsHashed(stored))
            {
                string[] parts = stored.Split('$');
                if (parts.Length != 4 || parts[0] != Scheme)
                    return false;

                if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int iterations)
                    || iterations <= 0
                    || iterations > MaxIterations)
                    return false;

                byte[] salt;
                byte[] expectedHash;
                try
                {
                    salt = Convert.FromBase64String(parts[2]);
                    expectedHash = Convert.FromBase64String(parts[3]);
                }
                catch (FormatException)
                {
                    return false;
                }

                if (salt.Length == 0 || expectedHash.Length == 0)
                    return false;

                byte[] actualHash = DeriveKey(password, salt, iterations, expectedHash.Length);

                bool match = CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
                if (match && (iterations < DefaultIterations || salt.Length < SaltSize || expectedHash.Length < HashSize))
                    needsRehash = true;
                return match;
            }

            // Legacy plaintext credential: constant-time check and signal transparent PBKDF2 migration.
            bool legacyMatch = CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(password),
                Encoding.UTF8.GetBytes(stored));
            if (legacyMatch)
                needsRehash = true;
            return legacyMatch;
        }

        private static byte[] DeriveKey(string password, byte[] salt, int iterations, int outputLength)
        {
            if (!useManagedPbkdf2)
            {
                try
                {
                    return Rfc2898DeriveBytes.Pbkdf2(
                        password,
                        salt,
                        iterations,
                        HashAlgorithmName.SHA256,
                        outputLength);
                }
                catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
                {
                    useManagedPbkdf2 = true;
                }
            }

            return DerivePbkdf2Sha256Managed(Encoding.UTF8.GetBytes(password), salt, iterations, outputLength);
        }

        public static byte[] DerivePbkdf2Sha256Managed(
            ReadOnlySpan<byte> password,
            ReadOnlySpan<byte> salt,
            int iterations,
            int outputLength)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(iterations);
            ArgumentOutOfRangeException.ThrowIfNegative(outputLength);
            if (outputLength == 0)
                return [];

            Span<byte> keyBlock = stackalloc byte[64];
            if (password.Length > 64)
                Sha256Hash(Sha256Iv, 0, password, keyBlock[..32]);
            else
                password.CopyTo(keyBlock);

            Span<byte> pad = stackalloc byte[64];
            Span<uint> ipadState = stackalloc uint[8];
            Span<uint> opadState = stackalloc uint[8];
            Sha256Iv.CopyTo(ipadState);
            Sha256Iv.CopyTo(opadState);

            for (int i = 0; i < 64; i++)
                pad[i] = (byte)(keyBlock[i] ^ 0x36);
            Sha256Compress(ipadState, pad);

            for (int i = 0; i < 64; i++)
                pad[i] = (byte)(keyBlock[i] ^ 0x5c);
            Sha256Compress(opadState, pad);

            byte[] output = new byte[outputLength];
            byte[] saltAndIndex = new byte[salt.Length + 4];
            salt.CopyTo(saltAndIndex);

            Span<byte> inner = stackalloc byte[32];
            Span<byte> u = stackalloc byte[32];
            Span<byte> t = stackalloc byte[32];

            int offset = 0;
            uint blockIndex = 1;
            while (offset < outputLength)
            {
                BinaryPrimitives.WriteUInt32BigEndian(saltAndIndex.AsSpan(salt.Length, 4), blockIndex++);
                Sha256Hash(ipadState, 512, saltAndIndex, inner);
                Sha256Hash(opadState, 512, inner, u);
                u.CopyTo(t);

                for (int i = 1; i < iterations; i++)
                {
                    Sha256Hash(ipadState, 512, u, inner);
                    Sha256Hash(opadState, 512, inner, u);
                    for (int j = 0; j < 32; j++)
                        t[j] ^= u[j];
                }

                int take = Math.Min(32, outputLength - offset);
                t[..take].CopyTo(output.AsSpan(offset, take));
                offset += take;
            }

            CryptographicOperations.ZeroMemory(keyBlock);
            CryptographicOperations.ZeroMemory(pad);
            return output;
        }

        private static ReadOnlySpan<uint> Sha256Iv =>
        [
            0x6a09e667u, 0xbb67ae85u, 0x3c6ef372u, 0xa54ff53au,
            0x510e527fu, 0x9b05688cu, 0x1f83d9abu, 0x5be0cd19u
        ];

        private static ReadOnlySpan<uint> Sha256K =>
        [
            0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
            0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
            0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
            0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
            0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
            0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
            0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
            0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u
        ];

        private static void Sha256Hash(ReadOnlySpan<uint> initialState, ulong prefixBits, ReadOnlySpan<byte> data, Span<byte> destination)
        {
            Span<uint> state = stackalloc uint[8];
            initialState.CopyTo(state);

            int offset = 0;
            while (data.Length - offset >= 64)
            {
                Sha256Compress(state, data.Slice(offset, 64));
                offset += 64;
            }

            Span<byte> tail = stackalloc byte[64];
            int remaining = data.Length - offset;
            if (remaining > 0)
                data.Slice(offset, remaining).CopyTo(tail);
            tail[remaining] = 0x80;

            if (remaining >= 56)
            {
                Sha256Compress(state, tail);
                tail.Clear();
            }

            BinaryPrimitives.WriteUInt64BigEndian(tail.Slice(56, 8), prefixBits + ((ulong)data.Length * 8UL));
            Sha256Compress(state, tail);

            for (int i = 0; i < 8; i++)
                BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(i * 4, 4), state[i]);
        }

        private static void Sha256Compress(Span<uint> state, ReadOnlySpan<byte> block)
        {
            Span<uint> w = stackalloc uint[64];
            for (int i = 0; i < 16; i++)
                w[i] = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(i * 4, 4));
            for (int i = 16; i < 64; i++)
            {
                uint s0 = BitOperations.RotateRight(w[i - 15], 7) ^ BitOperations.RotateRight(w[i - 15], 18) ^ (w[i - 15] >> 3);
                uint s1 = BitOperations.RotateRight(w[i - 2], 17) ^ BitOperations.RotateRight(w[i - 2], 19) ^ (w[i - 2] >> 10);
                w[i] = w[i - 16] + s0 + w[i - 7] + s1;
            }

            uint a = state[0], b = state[1], c = state[2], d = state[3];
            uint e = state[4], f = state[5], g = state[6], h = state[7];
            ReadOnlySpan<uint> k = Sha256K;

            for (int i = 0; i < 64; i++)
            {
                uint s1 = BitOperations.RotateRight(e, 6) ^ BitOperations.RotateRight(e, 11) ^ BitOperations.RotateRight(e, 25);
                uint ch = (e & f) ^ (~e & g);
                uint temp1 = h + s1 + ch + k[i] + w[i];
                uint s0 = BitOperations.RotateRight(a, 2) ^ BitOperations.RotateRight(a, 13) ^ BitOperations.RotateRight(a, 22);
                uint maj = (a & b) ^ (a & c) ^ (b & c);
                uint temp2 = s0 + maj;

                h = g;
                g = f;
                f = e;
                e = d + temp1;
                d = c;
                c = b;
                b = a;
                a = temp1 + temp2;
            }

            state[0] += a;
            state[1] += b;
            state[2] += c;
            state[3] += d;
            state[4] += e;
            state[5] += f;
            state[6] += g;
            state[7] += h;
        }
    }
}
