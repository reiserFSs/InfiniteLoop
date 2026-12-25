using System.Globalization;
using System.Text.RegularExpressions;
using MongoDB.Driver;

namespace AscNet.Common.Database.Transfer
{
    public sealed record BackupInfo(string Name, string Path, DateTime CreatedUtc, string Reason, long Bytes);

    /// <summary>
    /// Database archives kept on this machine. Every import and restore makes one first, so it can be undone. Their folder
    /// lives beside the database, not in the server folder an update replaces: <c>ASCNET_DB_TOOL_DIR</c> (set by the
    /// Android runtime), or the user's local application data.
    /// </summary>
    public static class DatabaseBackups
    {
        public const int KeepAutomatic = 20;
        private static readonly Regex FileName = new(@"^(\d{8}-\d{6}-\d{3})-([a-z0-9-]{1,40})\.ildb\z", RegexOptions.CultureInvariant);
        private static readonly Regex Reason = new(@"^[a-z0-9-]{1,40}\z", RegexOptions.CultureInvariant);

        public static string ToolDirectory
        {
            get
            {
                string? configured = Environment.GetEnvironmentVariable("ASCNET_DB_TOOL_DIR");
                if (!string.IsNullOrWhiteSpace(configured))
                    return Path.GetFullPath(configured);
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
                if (string.IsNullOrEmpty(local))
                    local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
                return Path.Combine(local, "AscNet");
            }
        }

        public static string DefaultDirectory => Path.Combine(ToolDirectory, "db-backups");

        public static bool IsValidName(string name) => FileName.IsMatch(name);

        /// <summary>
        /// A new file only this user can read (0600 on Unix): backups and uploads hold every player's save, account
        /// password hashes included.
        /// </summary>
        public static FileStream CreatePrivateFile(string path)
        {
            FileStreamOptions options = new()
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 1 << 16,
                Options = FileOptions.Asynchronous,
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            return new FileStream(path, options);
        }

        /// <summary>
        /// Takes a backup, then drops the oldest automatic ones beyond <see cref="KeepAutomatic"/>. <paramref name="inUse"/>
        /// is never dropped: a restore takes a backup first, and the file it is about to read may be the oldest.
        /// </summary>
        public static async Task<BackupInfo> CreateAsync(IMongoDatabase db, string directory, string reason, CancellationToken ct = default,
            string? inUse = null)
        {
            if (!Reason.IsMatch(reason))
                throw new ArgumentException("Invalid backup reason.", nameof(reason));
            Directory.CreateDirectory(directory);
            DateTime now = DateTime.UtcNow;
            string name;
            string path;
            do
            {
                name = now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "-" + reason + DatabaseArchive.Extension;
                path = Path.Combine(directory, name);
                now = now.AddMilliseconds(1);
            } while (File.Exists(path));
            await DatabaseArchive.ExportToFileAsync(db, path, reason, ct);
            Prune(directory, inUse);
            return Describe(path)!;
        }

        public static List<BackupInfo> List(string directory)
        {
            if (!Directory.Exists(directory))
                return new();
            return Directory.EnumerateFiles(directory, "*" + DatabaseArchive.Extension)
                .Select(Describe)
                .OfType<BackupInfo>()
                .OrderByDescending(b => b.Name, StringComparer.Ordinal)
                .ToList();
        }

        public static string? Resolve(string directory, string name) =>
            IsValidName(name) && File.Exists(Path.Combine(directory, name)) ? Path.Combine(directory, name) : null;

        private static BackupInfo? Describe(string path)
        {
            Match match = FileName.Match(Path.GetFileName(path));
            if (!match.Success)
                return null;
            DateTime created = DateTime.SpecifyKind(
                DateTime.ParseExact(match.Groups[1].Value, "yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture), DateTimeKind.Utc);
            return new BackupInfo(Path.GetFileName(path), path, created, match.Groups[2].Value, new FileInfo(path).Length);
        }

        /// <summary>Keeps the newest <paramref name="keep"/> backups made for <paramref name="reason"/>; returns how many went.</summary>
        public static int PruneReason(string directory, string reason, int keep)
        {
            int removed = 0;
            foreach (BackupInfo old in List(directory).Where(b => b.Reason == reason).Skip(Math.Max(0, keep)))
            {
                try
                {
                    File.Delete(old.Path);
                    removed++;
                }
                catch (IOException)
                {
                }
            }
            return removed;
        }

        /// <summary>Keeps the newest automatic backups; ones the player made by hand stay until they delete them.</summary>
        private static void Prune(string directory, string? inUse)
        {
            string? kept = inUse is null ? null : Path.GetFullPath(inUse);
            foreach (BackupInfo old in List(directory).Where(b => b.Reason.StartsWith("before-", StringComparison.Ordinal)).Skip(KeepAutomatic))
            {
                if (kept is not null && string.Equals(Path.GetFullPath(old.Path), kept, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    continue;
                try
                {
                    File.Delete(old.Path);
                }
                catch (IOException)
                {
                }
            }
        }
    }
}
