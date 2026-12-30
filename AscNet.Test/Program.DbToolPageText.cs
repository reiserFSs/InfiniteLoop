using System.Text.RegularExpressions;

namespace AscNet.Test
{
    internal static partial class Program
    {
        /// <summary>
        /// The page says every refusal the tool can send in the page's own language (an unknown code would show the
        /// server's English message), in both languages alike, and a screen's own wording never replaces a shared one
        /// (that text would then show for every screen's refusal of that kind). Also keeps the page's safety nets: copies of
        /// a player are dropped when the game may have changed them, and a failed tap still says why.
        /// </summary>
        private static async Task CheckPageErrorTexts(HttpClient anonymous)
        {
            string root = FindSolutionRoot();
            HashSet<string> codes = new(StringComparer.Ordinal);
            foreach (string dir in new[] { "AscNet.SDKServer", Path.Combine("AscNet.Common", "Database", "Transfer"), Path.Combine("AscNet.GameServer", "Game") })
                foreach (string file in Directory.EnumerateFiles(Path.Combine(root, dir), "*.cs", SearchOption.AllDirectories))
                {
                    if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
                        continue;
                    string text = File.ReadAllText(file);
                    foreach (Match m in Regex.Matches(text, "EditRejected\\(\"([a-z0-9-]+)\""))
                        codes.Add(m.Groups[1].Value);
                    if (Path.GetFileName(file).StartsWith("DbToolController", StringComparison.Ordinal) || Path.GetFileName(file) == "PlayerArchive.cs")
                        foreach (Match m in Regex.Matches(text, "error = (?:[^;\\n]*\\? )?\"([a-z0-9-]+)\""))
                            codes.Add(m.Groups[1].Value);
                }
            AssertEqual(true, codes.Count > 50 && codes.Contains("game-online") && codes.Contains("not-found"), "the refusal codes are found in the server's source: " + codes.Count);

            // Each file's error tables, in the order the file has them (Japanese, then English).
            static List<HashSet<string>> Tables(string script)
            {
                List<HashSet<string>> tables = new();
                foreach (Match start in Regex.Matches(script, "errors: \\{"))
                {
                    int depth = 1, i = start.Index + start.Length;
                    while (depth > 0 && i < script.Length)
                    {
                        if (script[i] == '{') depth++;
                        else if (script[i] == '}') depth--;
                        i++;
                    }
                    string body = script[(start.Index + start.Length)..(i - 1)];
                    tables.Add(Regex.Matches(body, "(?:^|[{,\\n])\\s*(?:'([a-z0-9-]+)'|([a-z]+)):").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToHashSet());
                }
                return tables;
            }
            string[] scripts = ["i18n.js", "character.js", "more.js", "rest.js", "content.js", "modes.js", "relink.js", "events.js", "gear.js", "handy.js"];
            Dictionary<string, List<HashSet<string>>> byFile = new();
            foreach (string name in scripts)
                byFile[name] = Tables(await anonymous.GetStringAsync("/dbtool/" + name));
            foreach ((string name, List<HashSet<string>> tables) in byFile)
            {
                AssertEqual(2, tables.Count, name + " has a Japanese and an English error table");
                AssertEqual("", string.Join(" ", tables[0].Except(tables[1]).Concat(tables[1].Except(tables[0])).Order()), name + " says the same refusals in both languages");
            }
            HashSet<string> said = byFile.Values.SelectMany(t => t[0]).ToHashSet();
            string[] unsaid = codes.Where(c => !said.Contains(c)).Order().ToArray();
            AssertEqual("", string.Join(" ", unsaid), "every refusal the tool sends has words in the page");
            HashSet<string> shared = byFile["i18n.js"][0];
            foreach ((string name, List<HashSet<string>> tables) in byFile.Where(f => f.Key != "i18n.js"))
                AssertEqual("", string.Join(" ", tables[0].Intersect(shared).Order()), name + " does not reword a refusal every screen shares");

            string app = await anonymous.GetStringAsync("/dbtool/app.js");
            AssertEqual(true, Regex.IsMatch(app, "visibilitychange[\\s\\S]{0,400}dataMayHaveChanged\\(\\)"), "coming back to the page reads players again");
            AssertEqual(true, Regex.IsMatch(app, "async function refreshStatus\\(\\)[\\s\\S]{0,500}dataMayHaveChanged\\(\\)"), "a game that connected or left makes the page read players again");
            AssertEqual(true, app.Contains("addEventListener('unhandledrejection'"), "a tap whose loading failed still says why");
        }

        private static string FindSolutionRoot()
        {
            for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "AscNet.sln")))
                    return dir.FullName;
            throw new DirectoryNotFoundException("AscNet.sln not found above the test binary.");
        }
    }
}
