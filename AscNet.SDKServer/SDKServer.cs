using AscNet.Logging;

namespace AscNet.SDKServer
{
    public class SDKServer
    {
        public static readonly Logger log = new(typeof(SDKServer), Logging.LogLevel.DEBUG, Logging.LogLevel.DEBUG);
        private static volatile WebApplication? runningApp;

        public static void Stop()
        {
            WebApplication? app = Interlocked.Exchange(ref runningApp, null);
            if (app is null)
                return;

            try
            {
                app.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                log.Warn($"SDKServer stop encountered {ex.GetType().Name}");
            }
        }

        internal static void ConfigureServices(WebApplicationBuilder builder)
        {
            builder.Services.AddResponseCompression(options =>
            {
                options.EnableForHttps = true;
                options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
                options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
                options.MimeTypes = Microsoft.AspNetCore.ResponseCompression.ResponseCompressionDefaults.MimeTypes.Concat(
                    ["text/tab-separated-values", "application/json", "text/html", "text/plain"]);
            });
            builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProviderOptions>(options =>
                options.Level = System.IO.Compression.CompressionLevel.Fastest);
            builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProviderOptions>(options =>
                options.Level = System.IO.Compression.CompressionLevel.Fastest);
        }

        internal static void ConfigureMiddleware(WebApplication app)
        {
            app.UseResponseCompression();
        }

        public static void Main(string[] args)
        {
            log.LogLevelColor[Logging.LogLevel.INFO] = ConsoleColor.Blue;
            var builder = WebApplication.CreateBuilder(args);

            // Disables default logger
            builder.Logging.ClearProviders();
            ConfigureServices(builder);

            var app = builder.Build();
            ConfigureMiddleware(app);

            foreach (string url in GetUrls(args))
                if (!app.Urls.Contains(url))
                    app.Urls.Add(url);

            if (!app.Urls.Any())
            {
                app.Urls.Add("http://*:80");
                app.Urls.Add("https://*:443");
            }

            app.UseMiddleware<RequestLoggingMiddleware>();

            IEnumerable<Type> controllers = AppDomain.CurrentDomain.GetAssemblies()
                .SelectMany(s => s.GetTypes())
                .Where(p => typeof(IRegisterable).IsAssignableFrom(p) && !p.IsInterface)
                .Select(x => x);

            foreach (Type controller in controllers)
            {
                controller.GetMethod(nameof(IRegisterable.Register))!.Invoke(null, new object[] { app });
#if DEBUG
                log.Info($"Registered HTTP controller '{controller.Name}'");
#endif
            }

            runningApp = app;
            new Thread(() =>
            {
                try
                {
                    app.Run();
                }
                catch (Exception ex)
                {
                    log.Error($"SDKServer stopped with error: {ex.GetType().Name}: {ex.Message}");
                }
            }).Start();
            log.Info($"{nameof(SDKServer)} started in port {string.Join(", ", app.Urls.Select(x => x.Split(':').Last()))}!");
        }

        private static IEnumerable<string> GetUrls(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--urls" && i + 1 < args.Length)
                    return args[i + 1].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (args[i].StartsWith("--urls=", StringComparison.Ordinal))
                    return args[i]["--urls=".Length..].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }

            return [];
        }

        private class RequestLoggingMiddleware
        {
            private readonly RequestDelegate _next;
            private static readonly PathString[] suppressedRoutes = ["/feedback"];

            /// <summary>
            /// The database tool's page asks for its files and data many times a minute; a successful read says nothing worth
            /// a log line. Its writes (journaled anyway) and every refusal or failure are still logged.
            /// </summary>
            private static bool QuietDbToolRead(HttpContext context) =>
                context.Request.Path.StartsWithSegments("/dbtool") && HttpMethods.IsGet(context.Request.Method) && context.Response.StatusCode < 400;

            public RequestLoggingMiddleware(RequestDelegate next)
            {
                _next = next;
            }

            public async Task Invoke(HttpContext context)
            {
                try
                {
                    await _next(context);
                }
                catch (Exception ex)
                {
                    log.Error($"Request failed: {ex.GetType().Name}");
                    throw;
                }
                finally
                {
                    if (!suppressedRoutes.Any(route => context.Request.Path == route) && !QuietDbToolRead(context))
                        log.Info($"{context.Response.StatusCode} {context.Request.Method} {context.Request.Path}");
                }
            }
        }
    }

    public interface IRegisterable
    {
        public abstract static void Register(WebApplication app);
    }
}
