using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AscNet.Common;
using AscNet.Common.Database.Transfer;

namespace AscNet.SDKServer.Controllers
{
    /// <summary>The few server options the database tool may change, as they are in the file now.</summary>
    public sealed record ServerSettingsView(string VerboseLevel, bool SkipCommonGuides, bool SaveClientLogs, IReadOnlyList<string> Files);

    /// <summary>
    /// The database tool's settings page. Only options that are safe for a player to change are offered; network,
    /// database and hosting settings belong to Setup and the launcher, and <c>Client.Debug</c> to the launcher's
    /// mod switch. Every other key in the file is kept as it is. The server reads its configuration once at start,
    /// so a change applies after a restart.
    /// </summary>
    public static class ServerSettings
    {
        /// <summary>The file the running server read (relative to its working directory).</summary>
        public const string RuntimeFile = "Configs/config.json";

        /// <summary>
        /// The PC launcher's persistent copy, which it installs over <see cref="RuntimeFile"/> before every start; a
        /// change written only to the runtime file would be lost there.
        /// </summary>
        public const string PersistentEnv = "ASCNET_PERSISTENT_CONFIG";

        public static readonly IReadOnlyList<string> Editable = new[] { "VerboseLevel", "SkipCommonGuides", "SaveClientLogs" };

        private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

        public static IReadOnlyList<string> Files(string runtimeFile = RuntimeFile)
        {
            List<string> files = new() { Path.GetFullPath(runtimeFile) };
            string? persistent = Environment.GetEnvironmentVariable(PersistentEnv);
            if (!string.IsNullOrWhiteSpace(persistent) && File.Exists(persistent))
                files.Add(Path.GetFullPath(persistent));
            return files;
        }

        public static ServerSettingsView Read(string runtimeFile = RuntimeFile)
        {
            JsonObject root = Load(runtimeFile);
            return new ServerSettingsView(
                root["VerboseLevel"] is JsonValue level && level.TryGetValue(out string? text) && Enum.TryParse(text, true, out VerboseLevel parsed)
                    ? parsed.ToString() : nameof(VerboseLevel.Normal),
                Flag(root, "SkipCommonGuides"), Flag(root, "SaveClientLogs"), Files(runtimeFile));
        }

        /// <summary>
        /// Applies the editable keys present in <paramref name="change"/> to every file in <see cref="Files"/>. Any other
        /// key is refused, so a typo or a network setting is never written silently.
        /// </summary>
        public static ServerSettingsView Update(JsonObject change, string runtimeFile = RuntimeFile)
        {
            Dictionary<string, JsonNode> values = new();
            foreach ((string key, JsonNode? value) in change)
            {
                if (!Editable.Contains(key))
                    throw new EditRejected("setting-not-editable", $"'{key}' cannot be changed here.");
                values[key] = key switch
                {
                    "VerboseLevel" => value is JsonValue v && v.TryGetValue(out string? text) && Enum.TryParse(text, true, out VerboseLevel level)
                        && Enum.IsDefined(level) && !int.TryParse(text, out _)
                        ? JsonValue.Create(level.ToString())!
                        : throw new EditRejected("bad-setting", "VerboseLevel is Silent, Normal, Debug or SuperDebug."),
                    _ => value is JsonValue b && b.TryGetValue(out bool flag)
                        ? JsonValue.Create(flag)!
                        : throw new EditRejected("bad-setting", $"'{key}' is true or false."),
                };
            }
            if (values.Count == 0)
                throw new EditRejected("missing", "Nothing to change.");
            // Every copy is read before any is written, so a broken copy leaves both files as they were.
            List<(string File, JsonObject Root)> copies = Files(runtimeFile).Select(file => (file, Load(file))).ToList();
            foreach ((string file, JsonObject root) in copies)
            {
                foreach ((string key, JsonNode value) in values)
                    root[key] = value.DeepClone();
                WriteAtomic(file, root);
            }
            return Read(runtimeFile);
        }

        private static bool Flag(JsonObject root, string key) =>
            root[key] is JsonValue value && value.TryGetValue(out bool flag) && flag;

        private static JsonObject Load(string file)
        {
            if (!File.Exists(file))
                throw new EditRejected("no-config", $"The server settings file was not found ({Path.GetFileName(file)}).");
            try
            {
                return JsonNode.Parse(File.ReadAllText(file), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                    ?? throw new EditRejected("bad-config", "The server settings file is not a JSON object.");
            }
            catch (JsonException)
            {
                throw new EditRejected("bad-config", "The server settings file is not valid JSON; fix it by hand first.");
            }
        }

        private static void WriteAtomic(string file, JsonObject root)
        {
            string full = Path.GetFullPath(file);
            string temporary = full + ".dbtool-" + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(root.ToJsonString(Indented) + "\n");
                    stream.Write(bytes);
                    stream.Flush(true);
                }
                File.Move(temporary, full, true);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
    }
}
