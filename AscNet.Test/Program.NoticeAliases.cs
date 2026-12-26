using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Newtonsoft.Json.Linq;

namespace AscNet.Test;

internal partial class Program
{
    // The Android server pack stores identical notice version folders once (Android/server_parts.py) and lists the left-out
    // versions in Configs/Notices/aliases.json. Both versions' notice URLs answer from the kept folder (its region sets,
    // pictures and pages too); a version with a folder of its own is answered from it whatever the alias says; an alias wins
    // over the nearest lower version; an alias that is not a plain folder name, or names no folder, is ignored.
    private static async Task ValidateNoticeAliases()
    {
        string originalDirectory = Directory.GetCurrentDirectory();
        string tag = Guid.NewGuid().ToString("N")[..12];
        string root = Path.Combine(Path.GetTempPath(), $"ascnet-notice-aliases-{tag}");
        string notices = Path.Combine(root, "Configs", "Notices");
        string kept = Path.Combine(notices, "4.9.0");
        string region = $"com.test.alias{tag}";
        string gamePackage = $"com.test.game{tag}";
        byte[] picture = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Encoding.ASCII.GetBytes(tag)];
        string page = $"<html><body>alias {tag}</body></html>";

        static void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        static string Menu(string id) => new JObject { ["Id"] = id, ["Content"] = new JArray() }.ToString();

        try
        {
            Write(Path.Combine(kept, "SecondMenuNotice.json"), Menu($"kept-{tag}"));
            Write(Path.Combine(kept, region, "SecondMenuNotice.json"), Menu($"kept-region-{tag}"));
            Write(Path.Combine(kept, "GameNotice.json"), new JArray(new JObject { ["Title"] = $"kept game {tag}", ["Content"] = new JArray() }).ToString());
            Write(Path.Combine(kept, "client", "notice", "html", $"alias-{tag}.html"), page);
            Directory.CreateDirectory(Path.Combine(kept, "client", "notice", "pic"));
            File.WriteAllBytes(Path.Combine(kept, "client", "notice", "pic", $"alias-{tag}.png"), picture);
            // Without the alias, 7.0.0 would be answered from this nearest lower version.
            Write(Path.Combine(notices, "5.0.0", "SecondMenuNotice.json"), Menu($"lower-{tag}"));
            Write(Path.Combine(root, "Configs", "outside", "SecondMenuNotice.json"), Menu($"outside-{tag}"));
            Write(Path.Combine(notices, "aliases.json"),
                new JObject { ["7.0.0"] = "4.9.0", ["6.0.0"] = "../outside", ["8.0.0"] = "9.9.9" }.ToString());

            Directory.SetCurrentDirectory(root);
            await using WebApplication app = CreateConfigControllerTestApp();
            await app.StartAsync();
            try
            {
                using HttpClient client = new() { BaseAddress = new Uri(BoundAddress(app)) };
                async Task<string> MenuId(string package, string version, string form)
                {
                    string url = form == "config"
                        ? $"/prod/client/notice/config/{package}/{version}/SecondMenuNotice.json"
                        : $"/prod/client/notice/{package}/{version}/standalone/SecondMenuNotice.json";
                    return JObject.Parse(await client.GetStringAsync(url)).Value<string>("Id")!;
                }

                const string en = "com.kurogame.punishing.grayraven.en";
                foreach (string form in new[] { "config", "standalone" })
                {
                    AssertEqual($"kept-{tag}", await MenuId(en, "4.9.0", form), $"notice alias: 4.9.0 {form} from its own folder");
                    AssertEqual($"kept-{tag}", await MenuId(en, "7.0.0", form), $"notice alias: 7.0.0 {form} from the kept 4.9.0 folder");
                    AssertEqual($"kept-{tag}", await MenuId(en, "7.1.0", form), $"notice alias: 7.1.0 {form} uses nearest version 7.0.0");
                    AssertEqual($"kept-region-{tag}", await MenuId(region, "7.0.0", form), $"notice alias: 7.0.0 {form} region set from the kept folder");
                }
                AssertEqual($"lower-{tag}", await MenuId(en, "6.0.0", "config"), "notice alias: an alias leaving Configs/Notices is ignored");
                AssertEqual($"kept-{tag}", await MenuId(en, "8.0.0", "config"), "notice alias: a missing target is skipped, leaving 7.0.0 as the nearest version");

                JArray games = JArray.Parse(await client.GetStringAsync($"/prod/client/notice/config/{gamePackage}/7.0.0/GameNotice.json"));
                AssertEqual($"kept game {tag}", games.Last!.Value<string>("Title"), "notice alias: 7.0.0 GameNotice from the kept folder");
                byte[] servedPicture = await client.GetByteArrayAsync($"/prod/client/notice/pic/alias-{tag}.png");
                AssertEqual(true, servedPicture.AsSpan().SequenceEqual(picture), "notice alias: picture of the kept folder served");
                AssertEqual(page, await client.GetStringAsync($"/prod/client/notice/html/alias-{tag}.html"), "notice alias: page of the kept folder served");

                // The day 7.0.0 differs again it is packed as its own folder, which wins over a stale alias.
                Write(Path.Combine(notices, "7.0.0", "SecondMenuNotice.json"), Menu($"own-{tag}"));
                AssertEqual($"own-{tag}", await MenuId(en, "7.0.0", "config"), "notice alias: 7.0.0 from its own folder once it has one");
                AssertEqual($"own-{tag}", await MenuId(en, "7.1.0", "config"), "notice alias: the real folder also wins when used as a fallback");
                AssertEqual($"kept-{tag}", await MenuId(en, "4.9.0", "config"), "notice alias: 4.9.0 unchanged when 7.0.0 has its own folder");

                using HttpResponseMessage missing = await client.GetAsync($"/prod/client/notice/pic/missing-{tag}.png");
                AssertEqual(HttpStatusCode.NotFound, missing.StatusCode, "notice alias: unknown picture still 404");
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            Directory.SetCurrentDirectory(originalDirectory);
            Directory.Delete(root, recursive: true);
        }
    }
}
