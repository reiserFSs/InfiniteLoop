using System.Text.Json;
using AscNet.Common.Database.Transfer;

namespace AscNet
{
    /// <summary>
    /// Database export, import and backups without starting the server, for the launchers and for people at a terminal.
    /// Each command prints one JSON object on stdout. Exit codes: 0 done, 1 failed, 2 bad arguments, 3 not a valid archive,
    /// 4 the server is running (import and restore need it stopped).
    /// </summary>
    internal static class DbCommandLine
    {
        public static bool Handles(string[] args) => args.Length > 0 && args[0] is "--db-export" or "--db-import" or "--db-verify"
            or "--db-backup" or "--db-list-backups";

        public static int Run(string[] args, Action useResourceWorkingDirectory)
        {
            string? path = args.Length > 1 ? args[1] : null;
            try
            {
                switch (args[0])
                {
                    case "--db-verify":
                        if (path is null)
                            return Usage();
                        return Print(new { ok = true, manifest = Summary(DatabaseArchive.Verify(path)) });
                    case "--db-list-backups":
                        return Print(new
                        {
                            ok = true,
                            directory = DatabaseBackups.DefaultDirectory,
                            backups = DatabaseBackups.List(DatabaseBackups.DefaultDirectory)
                                .Select(b => new { b.Name, b.CreatedUtc, b.Reason, b.Bytes }),
                        });
                }

                useResourceWorkingDirectory();
                var db = Common.Common.db;
                switch (args[0])
                {
                    case "--db-export":
                    {
                        if (path is null)
                            return Usage();
                        ArchiveManifest manifest = DatabaseArchive.ExportToFileAsync(db, Path.GetFullPath(path)).GetAwaiter().GetResult();
                        return Print(new { ok = true, path = Path.GetFullPath(path), manifest = Summary(manifest) });
                    }
                    case "--db-backup":
                    {
                        string reason = path ?? "manual";
                        BackupInfo backup = DatabaseBackups.CreateAsync(db, DatabaseBackups.DefaultDirectory, reason).GetAwaiter().GetResult();
                        return Print(new { ok = true, path = backup.Path });
                    }
                    case "--db-import":
                    {
                        if (path is null || args.Length > 3 || (args.Length == 3 && args[2] != "--no-backup"))
                            return Usage();
                        if (DbToolAccess.IsServerRunning(db))
                        {
                            Print(new { ok = false, error = "server-running" });
                            return 4;
                        }
                        string? backups = args.Length == 3 ? null : DatabaseBackups.DefaultDirectory;
                        ImportResult result = DatabaseArchive.ImportAsync(db, Path.GetFullPath(path), backups).GetAwaiter().GetResult();
                        return Print(new { ok = true, backup = result.BackupPath, dropped = result.DroppedCollections, manifest = Summary(result.Imported) });
                    }
                }
                return Usage();
            }
            catch (ArchiveException ex)
            {
                Print(new { ok = false, error = "invalid-archive", message = ex.Message });
                return 3;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                Print(new { ok = false, error = "not-found", message = ex.Message });
                return 2;
            }
            catch (Exception ex)
            {
                Print(new { ok = false, error = ex.GetType().Name, message = ex.Message });
                return 1;
            }
        }

        private static object Summary(ArchiveManifest manifest) => new
        {
            manifest.CreatedUtc,
            manifest.Platform,
            manifest.Database,
            collections = manifest.Collections.Count,
            documents = manifest.DocumentCount,
        };

        private static int Usage()
        {
            Console.Error.WriteLine("usage: AscNet --db-export <file> | --db-verify <file> | --db-import <file> [--no-backup] | --db-backup [reason] | --db-list-backups");
            return 2;
        }

        private static int Print(object value)
        {
            Console.WriteLine(JsonSerializer.Serialize(value, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return 0;
        }
    }
}
