using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AscNet.Common.Util;

namespace AscNet.SDKServer.Controllers
{
    public partial class DbToolController
    {
        /// <summary>One page file, held in memory with its compressed forms and a version made from its bytes.</summary>
        internal sealed record PageFile(string ContentType, byte[] Plain, byte[] Brotli, byte[] Gzip, string Version)
        {
            public string ETag => $"\"{Version}\"";
        }

        /// <summary>
        /// The page as the browser gets it: index.html names one script, <c>bundle.js</c>, which holds every script the
        /// file lists, in its order; it and the style sheet are named with their version, so the browser keeps them until a
        /// new server sends other files. Built once, compressed once.
        /// </summary>
        internal static readonly Lazy<IReadOnlyDictionary<string, PageFile>> PageFiles = new(BuildPageFiles);

        private static readonly Regex ScriptTag = new("<script src=\"([a-z0-9]+\\.js)\"></script>\\r?\\n?", RegexOptions.Compiled);

        private static Dictionary<string, PageFile> BuildPageFiles()
        {
            Dictionary<string, PageFile> files = new();
            string Text(string name)
            {
                using Stream stream = typeof(DbToolController).Assembly.GetManifestResourceStream("AscNet.SDKServer.DbTool." + name)
                    ?? throw new InvalidOperationException("missing page file " + name);
                using StreamReader reader = new(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
            foreach (string script in PageScripts)
                files[script] = Make("text/javascript; charset=utf-8", Text(script));
            PageFile css = Make("text/css; charset=utf-8", Text("app.css"));
            files["app.css"] = css;

            string html = Text("index.html");
            List<string> order = ScriptTag.Matches(html).Select(m => m.Groups[1].Value).ToList();
            StringBuilder bundle = new();
            foreach (string script in order)
                bundle.Append("// ").Append(script).Append('\n').Append(Text(script)).Append("\n;\n");
            PageFile js = Make("text/javascript; charset=utf-8", bundle.ToString());
            files["bundle.js"] = js;

            int first = order.Count > 0 ? ScriptTag.Match(html).Index : -1;
            html = ScriptTag.Replace(html, "");
            if (first >= 0)
                html = html.Insert(first, $"<script src=\"bundle.js?v={js.Version}\"></script>\n");
            html = html.Replace("href=\"app.css\"", $"href=\"app.css?v={css.Version}\"");
            files["index.html"] = Make("text/html; charset=utf-8", html);
            return files;
        }

        private static PageFile Make(string contentType, string text)
        {
            byte[] plain = Encoding.UTF8.GetBytes(text);
            string version = Convert.ToHexString(SHA256.HashData(plain), 0, 8).ToLowerInvariant();
            return new PageFile(contentType, plain, Compress(plain, s => new BrotliStream(s, CompressionLevel.Optimal, true)),
                Compress(plain, s => new GZipStream(s, CompressionLevel.Optimal, true)), version);
        }

        private static byte[] Compress(byte[] plain, Func<Stream, Stream> wrap)
        {
            using MemoryStream output = new();
            using (Stream z = wrap(output))
                z.Write(plain);
            return output.ToArray();
        }

        private static async Task Asset(HttpContext ctx, string name)
        {
            if (!LocalOnly(ctx, out int refused))
            {
                ctx.Response.StatusCode = refused;
                return;
            }
            if (!PageFiles.Value.TryGetValue(name, out PageFile? file))
            {
                ctx.Response.StatusCode = 404;
                return;
            }
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            ctx.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'";
            // A file asked for by its current version never changes; anything else is checked with the server each time.
            bool versioned = ctx.Request.Query["v"] == file.Version;
            ctx.Response.Headers.CacheControl = versioned ? "private, max-age=31536000, immutable" : "no-cache";
            ctx.Response.Headers.ETag = file.ETag;
            ctx.Response.Headers.Vary = "Accept-Encoding";
            if (ctx.Request.Headers.IfNoneMatch.Any(v => v is not null && v.Split(',').Any(tag => tag.Trim() == file.ETag || tag.Trim() == "*")))
            {
                ctx.Response.StatusCode = 304;
                return;
            }
            ctx.Response.ContentType = file.ContentType;
            string accept = ctx.Request.Headers.AcceptEncoding.ToString();
            byte[] body = file.Plain;
            if (Accepts(accept, "br")) { body = file.Brotli; ctx.Response.Headers.ContentEncoding = "br"; }
            else if (Accepts(accept, "gzip")) { body = file.Gzip; ctx.Response.Headers.ContentEncoding = "gzip"; }
            ctx.Response.ContentLength = body.Length;
            if (!HttpMethods.IsHead(ctx.Request.Method))
                await ctx.Response.Body.WriteAsync(body, ctx.RequestAborted);
        }

        private static bool Accepts(string header, string coding) =>
            header.Split(',').Select(part => part.Split(';')).Any(p => p[0].Trim().Equals(coding, StringComparison.OrdinalIgnoreCase)
                && !(p.Length > 1 && p[1].Trim().Replace(" ", "") is "q=0" or "q=0.0" or "q=0.00" or "q=0.000"));
    }
}
