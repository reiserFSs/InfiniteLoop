using System.Globalization;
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

        public static string Hash(string password)
        {
            ArgumentNullException.ThrowIfNull(password);

            byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
            byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
                password,
                salt,
                DefaultIterations,
                HashAlgorithmName.SHA256,
                HashSize);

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

                byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(
                    password,
                    salt,
                    iterations,
                    HashAlgorithmName.SHA256,
                    expectedHash.Length);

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
    }
}
