using System.Text.Json;

namespace AscNet.Common.Database.Transfer
{
    /// <summary>When the server takes a backup by itself: how often, and how many of those it keeps.</summary>
    public sealed record AutoBackupSettings(bool Enabled, int Hours, int Keep)
    {
        public const int MinHours = 1;
        public const int MaxHours = 24 * 30;
        public const int MinKeep = 1;
        public const int MaxKeep = 50;

        /// <summary>On by default: one backup a day while the game is closed, the newest five kept.</summary>
        public static AutoBackupSettings Default { get; } = new(true, 24, 5);

        public AutoBackupSettings Checked()
        {
            if (Hours is < MinHours or > MaxHours)
                throw new EditRejected("bad-number", $"'hours' must be {MinHours} to {MaxHours}.");
            if (Keep is < MinKeep or > MaxKeep)
                throw new EditRejected("bad-number", $"'keep' must be {MinKeep} to {MaxKeep}.");
            return this;
        }
    }

    /// <summary>
    /// The automatic backup's settings file (in the tool folder, so it belongs to this install) and the decision whether
    /// one is due. Taking it is the caller's job, under the same lock and with the game closed like any backup.
    /// </summary>
    public static class AutoBackup
    {
        public const string Reason = "auto";
        public const string FileName = "auto-backup.json";
        private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
        private static readonly object FileLock = new();

        public static string SettingsPath => Path.Combine(DatabaseBackups.ToolDirectory, FileName);

        public static AutoBackupSettings Load()
        {
            lock (FileLock)
            {
                try
                {
                    if (!File.Exists(SettingsPath))
                        return AutoBackupSettings.Default;
                    AutoBackupSettings? read = JsonSerializer.Deserialize<AutoBackupSettings>(File.ReadAllText(SettingsPath), Json);
                    return read is null ? AutoBackupSettings.Default : read.Checked();
                }
                catch (Exception ex) when (ex is IOException or JsonException or EditRejected or UnauthorizedAccessException)
                {
                    return AutoBackupSettings.Default;
                }
            }
        }

        public static AutoBackupSettings Save(AutoBackupSettings settings)
        {
            settings.Checked();
            lock (FileLock)
            {
                Directory.CreateDirectory(DatabaseBackups.ToolDirectory);
                string temporary = SettingsPath + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(settings, Json));
                File.Move(temporary, SettingsPath, overwrite: true);
            }
            return settings;
        }

        /// <summary>The newest backup of any kind: a backup taken before an import counts as much as an automatic one.</summary>
        public static DateTime? LastBackupUtc(string directory) =>
            DatabaseBackups.List(directory).Select(b => (DateTime?)b.CreatedUtc).FirstOrDefault();

        /// <summary>Whether an automatic backup is due at <paramref name="nowUtc"/>.</summary>
        public static bool Due(AutoBackupSettings settings, DateTime? lastUtc, DateTime nowUtc) =>
            settings.Enabled && (lastUtc is null || nowUtc - lastUtc.Value >= TimeSpan.FromHours(settings.Hours));

        /// <summary>When the next one is due (null when off).</summary>
        public static DateTime? NextUtc(AutoBackupSettings settings, DateTime? lastUtc, DateTime nowUtc) =>
            !settings.Enabled ? null : lastUtc is null ? nowUtc : lastUtc.Value.AddHours(settings.Hours);
    }
}
