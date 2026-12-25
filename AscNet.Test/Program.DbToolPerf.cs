using System.IO.Compression;
using System.Net;
using System.Reflection;
using AscNet.SDKServer.Controllers;

namespace AscNet.Test
{
    internal static partial class Program
    {
        /// <summary>
        /// The page is one versioned script and style sheet that the browser keeps; the page itself is checked with the
        /// server each time (304 when unchanged), and its files are sent compressed once, the same bytes as plain.
        /// </summary>
        private static async Task CheckPageCaching(HttpClient anonymous, string pageHtml, HttpResponseMessage page)
        {
            AssertEqual("no-cache", page.Headers.CacheControl?.ToString(), "the page itself is checked with the server each time");
            AssertEqual(true, page.Headers.ETag is not null, "with a version tag");
            using (HttpRequestMessage again = new(HttpMethod.Get, "/dbtool/"))
            {
                again.Headers.IfNoneMatch.Add(page.Headers.ETag!);
                AssertEqual(HttpStatusCode.NotModified, (await anonymous.SendAsync(again)).StatusCode, "an unchanged page is not sent again");
            }
            using (HttpRequestMessage other = new(HttpMethod.Get, "/dbtool/"))
            {
                other.Headers.IfNoneMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue("\"0000000000000000\""));
                AssertEqual(HttpStatusCode.OK, (await anonymous.SendAsync(other)).StatusCode, "a page the browser holds in another version is sent");
            }
            string bundlePath = System.Text.RegularExpressions.Regex.Match(pageHtml, "src=\"(bundle\\.js\\?v=[0-9a-f]+)\"").Groups[1].Value;
            AssertEqual(true, bundlePath.Length > 0, "the page loads the bundle");
            string bundle = await anonymous.GetStringAsync("/dbtool/" + bundlePath);
            string[] scripts = (string[])typeof(DbToolController).GetField("PageScripts", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            int last = -1;
            foreach (string script in scripts.OrderBy(s => bundle.IndexOf("// " + s + "\n", StringComparison.Ordinal)))
            {
                string text = await anonymous.GetStringAsync("/dbtool/" + script);
                int at = bundle.IndexOf(text, StringComparison.Ordinal);
                AssertEqual(true, at > last, script + " is in the bundle whole, in the page's order");
                last = at;
            }
            HttpResponseMessage unversioned = await anonymous.GetAsync("/dbtool/bundle.js");
            AssertEqual("no-cache", unversioned.Headers.CacheControl?.ToString(), "a file asked for without its version is checked each time");
            HttpResponseMessage stale = await anonymous.GetAsync("/dbtool/bundle.js?v=0000000000000000");
            AssertEqual("no-cache", stale.Headers.CacheControl?.ToString(), "or with an old version");
            foreach (string coding in new[] { "br", "gzip" })
            {
                using HttpRequestMessage packed = new(HttpMethod.Get, "/dbtool/" + bundlePath);
                packed.Headers.AcceptEncoding.ParseAdd(coding);
                HttpResponseMessage answer = await anonymous.SendAsync(packed);
                AssertEqual(coding, answer.Content.Headers.ContentEncoding.SingleOrDefault(), "the bundle is sent as " + coding);
                await using Stream raw = await answer.Content.ReadAsStreamAsync();
                await using Stream unpacked = coding == "br" ? new BrotliStream(raw, CompressionMode.Decompress) : new GZipStream(raw, CompressionMode.Decompress);
                using StreamReader reader = new(unpacked);
                AssertEqual(bundle, await reader.ReadToEndAsync(), coding + " holds the same script");
            }
        }
    }
}
