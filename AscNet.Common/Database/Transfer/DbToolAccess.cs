using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AscNet.Common.Database.Transfer
{
    /// <summary>
    /// The secret that opens the database tool, made fresh each time the server starts. The launchers read it to open the
    /// tool for the player: Android from the database it already signs in to, the PC launcher from a file in the tool folder.
    /// Whoever can read either can already change the database directly, so this adds no new way in. The same record says
    /// which process is serving, so an offline import can refuse while the server runs.
    /// </summary>
    public static class DbToolAccess
    {
        public const string Collection = "dbtool_access";
        public const string RecordId = "server";
        public const string TokenFileName = "dbtool-token";
        private static string? currentToken;

        public static string? CurrentToken => currentToken;

        public static string Start(IMongoDatabase db, int httpPort)
        {
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            BsonDocument record = new()
            {
                { "_id", RecordId },
                { "token", token },
                { "pid", Environment.ProcessId },
                { "machine", Environment.MachineName },
                { "http_port", httpPort },
                { "started_utc", DateTime.UtcNow },
            };
            db.GetCollection<BsonDocument>(Collection).ReplaceOne(new BsonDocument("_id", RecordId), record,
                new ReplaceOptions { IsUpsert = true });
            currentToken = token;
            try
            {
                WriteTokenFile(token, httpPort);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The Android launcher reads the record instead. The PC launcher needs the file, so it cannot open the tool
                // until the folder is writable; the token itself is never written to the log.
            }
            return token;
        }

        public static void Stop(IMongoDatabase db)
        {
            if (currentToken is null)
                return;
            try
            {
                db.GetCollection<BsonDocument>(Collection).DeleteOne(new BsonDocument { { "_id", RecordId }, { "token", currentToken } });
                string file = Path.Combine(DatabaseBackups.ToolDirectory, TokenFileName);
                if (File.Exists(file) && File.ReadAllText(file).Contains(currentToken, StringComparison.Ordinal))
                    File.Delete(file);
            }
            catch (Exception)
            {
            }
            currentToken = null;
        }

        private static void WriteTokenFile(string token, int httpPort)
        {
            string directory = DatabaseBackups.ToolDirectory;
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, TokenFileName);
            string temporary = path + "." + Environment.ProcessId + ".tmp";
            FileStreamOptions options = new() { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (FileStream file = new(temporary, options))
                file.Write(Encoding.UTF8.GetBytes($"{token}\n{httpPort}\n"));
            File.Move(temporary, path, overwrite: true);
        }

        public static bool IsValid(string? provided)
        {
            string? expected = currentToken;
            if (expected is null || provided is null || provided.Length != expected.Length)
                return false;
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(provided), Encoding.ASCII.GetBytes(expected));
        }

        /// <summary>Whether another live process on this machine is serving this database.</summary>
        public static bool IsServerRunning(IMongoDatabase db)
        {
            BsonDocument? record = db.GetCollection<BsonDocument>(Collection).Find(new BsonDocument("_id", RecordId)).FirstOrDefault();
            if (record is null || record.GetValue("machine", "").AsString != Environment.MachineName)
                return false;
            BsonValue pidValue = record.GetValue("pid", BsonNull.Value);
            if (!pidValue.IsInt32 && !pidValue.IsInt64)
                return false;
            int pid = (int)pidValue.ToInt64();
            if (pid == Environment.ProcessId)
                return false;
            try
            {
                using Process process = Process.GetProcessById(pid);
                // A stale record whose pid now belongs to an unrelated process must not block an import.
                string name = process.ProcessName;
                return !process.HasExited && (name.Contains("dotnet", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("AscNet", StringComparison.OrdinalIgnoreCase));
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }
}
