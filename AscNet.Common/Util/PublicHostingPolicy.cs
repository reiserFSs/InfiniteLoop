using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AscNet.Common.Util
{
    public static class PublicHostingPolicy
    {
        public const string PublicModeEnv = "ASCNET_PUBLIC_MODE";
        public const string DisablePlayerCommandsEnv = "ASCNET_DISABLE_PLAYER_COMMANDS";
        public const string AdminApiKeyEnv = "ASCNET_ADMIN_API_KEY";
        public const string AdminUidsEnv = "ASCNET_ADMIN_UIDS";
        public const string AdminApiKeyHeaderName = "X-AscNet-Admin-Key";

        public static bool IsPublicMode => IsEnvFlagEnabled(PublicModeEnv);

        public static bool ArePlayerCommandsDisabled => IsEnvFlagEnabled(DisablePlayerCommandsEnv);

        public static bool HasAdminApiKey => GetAdminApiKey() is not null;

        public static bool IsValidAdminApiKey(string? providedKey)
        {
            string? expected = GetAdminApiKey();
            if (expected is null || string.IsNullOrEmpty(providedKey))
                return false;

            // Hash both values so FixedTimeEquals does not leak key length.
            byte[] expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
            byte[] providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(providedKey));
            return CryptographicOperations.FixedTimeEquals(expectedHash, providedHash);
        }

        public static bool IsAdminUid(long uid)
        {
            if (uid <= 0)
                return false;

            string? raw = Environment.GetEnvironmentVariable(AdminUidsEnv);
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out long adminUid)
                    && adminUid == uid)
                {
                    return true;
                }
            }

            return false;
        }

        public static bool CanExecuteHttpCommand(string? adminKeyHeader)
        {
            if (!IsPublicMode && !ArePlayerCommandsDisabled && !HasAdminApiKey)
                return true;

            return IsValidAdminApiKey(adminKeyHeader);
        }

        public static bool CanExecuteChatCommand(long uid)
        {
            if (!IsPublicMode && !ArePlayerCommandsDisabled)
                return true;

            return IsAdminUid(uid);
        }

        private static bool IsEnvFlagEnabled(string name)
        {
            string? value = Environment.GetEnvironmentVariable(name)?.Trim();
            return string.Equals(value, "1", StringComparison.Ordinal)
                || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static string? GetAdminApiKey()
        {
            string? value = Environment.GetEnvironmentVariable(AdminApiKeyEnv);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
    }
}
