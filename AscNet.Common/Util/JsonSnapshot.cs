using Newtonsoft.Json.Linq;

namespace AscNet.Common.Util
{
    public static class JsonSnapshot
    {
        public static JObject LoadObject(string relativePath)
        {
            string path = ResolvePath(relativePath);
            return File.Exists(path)
                ? JObject.Parse(File.ReadAllText(path))
                : new JObject();
        }

        public static string LoadText(string relativePath)
        {
            string path = ResolvePath(relativePath);
            return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        }

        public static int ReadInt(JObject data, string name)
        {
            return data[name]?.Value<int>() ?? 0;
        }

        public static List<dynamic> ReadDynamicList(JToken? token)
        {
            if (token is not JArray array)
                return [];

            List<dynamic> result = new();
            foreach (JToken value in array)
            {
                result.Add(ReadDynamic(value)!);
            }

            return result;
        }

        public static dynamic? ReadDynamic(JToken? token)
        {
            if (token is null || token.Type == JTokenType.Null)
                return null;

            return token.Type switch
            {
                JTokenType.Object => ReadDynamicDictionary((JObject)token),
                JTokenType.Array => ReadDynamicList(token),
                JTokenType.Boolean => token.Value<bool>(),
                JTokenType.Integer => ReadInteger(token),
                JTokenType.Float => token.Value<double>(),
                JTokenType.String => token.Value<string>(),
                _ => null
            };
        }

        private static object ReadInteger(JToken token)
        {
            long value = token.Value<long>();
            return value >= int.MinValue && value <= int.MaxValue
                ? (int)value
                : value;
        }

        private static Dictionary<dynamic, dynamic> ReadDynamicDictionary(JObject data)
        {
            Dictionary<dynamic, dynamic> result = new();
            foreach (JProperty property in data.Properties())
            {
                dynamic key = int.TryParse(property.Name, out int numericKey)
                    ? numericKey
                    : property.Name;
                result[key] = ReadDynamic(property.Value);
            }

            return result;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Cwd, string RelativePath), string> ResolvedFileCache = new();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Cwd, string RelativePath), string> ResolvedDirCache = new();

        public static string ResolvePath(string relativePath)
        {
            string cwd = Directory.GetCurrentDirectory();
            var key = (cwd, relativePath);
            if (ResolvedFileCache.TryGetValue(key, out string? cached))
                return cached;

            foreach (string root in CandidateRoots(cwd))
            {
                string directPath = Path.Combine(root, relativePath);
                if (File.Exists(directPath))
                {
                    ResolvedFileCache.TryAdd(key, directPath);
                    return directPath;
                }

                string resourcePath = Path.Combine(root, "Resources", relativePath);
                if (File.Exists(resourcePath))
                {
                    ResolvedFileCache.TryAdd(key, resourcePath);
                    return resourcePath;
                }
            }

            return Path.Combine("Resources", relativePath);
        }

        public static string ResolveDirectoryPath(string relativePath)
        {
            string cwd = Directory.GetCurrentDirectory();
            var key = (cwd, relativePath);
            if (ResolvedDirCache.TryGetValue(key, out string? cached))
                return cached;

            foreach (string root in CandidateRoots(cwd))
            {
                string directPath = Path.Combine(root, relativePath);
                if (Directory.Exists(directPath))
                {
                    ResolvedDirCache.TryAdd(key, directPath);
                    return directPath;
                }

                string resourcePath = Path.Combine(root, "Resources", relativePath);
                if (Directory.Exists(resourcePath))
                {
                    ResolvedDirCache.TryAdd(key, resourcePath);
                    return resourcePath;
                }
            }

            return Path.Combine("Resources", relativePath);
        }

        private static IEnumerable<string> CandidateRoots(string cwd)
        {
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
            foreach (string start in new[] { cwd, AppContext.BaseDirectory })
            {
                for (DirectoryInfo? directory = new(start); directory is not null; directory = directory.Parent)
                {
                    if (seen.Add(directory.FullName))
                        yield return directory.FullName;
                }
            }
        }
    }
}
