using AscNet.Common.Database;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Commands;
using AscNet.SDKServer.Models ;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;

namespace AscNet.SDKServer.Controllers
{
    public class CommandController : IRegisterable
    {
        private static string? GetAdminKeyHeader(HttpContext ctx)
        {
            return ctx.Request.Headers.TryGetValue(PublicHostingPolicy.AdminApiKeyHeaderName, out var values) && values.Count == 1
                ? values[0]
                : null;
        }

        public static void Register(WebApplication app)
        {
            app.MapGet("/api/AscNet/commands", (HttpContext ctx) =>
            {
                ctx.Response.ContentType = "application/json; charset=utf-8";
                if (!AccountController.TryCheckSharedAuthRateLimit(ctx))
                {
                    ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    return ctx.Response.WriteAsync(JsonConvert.SerializeObject(new { msg = "Too many requests" }));
                }
                if (!PublicHostingPolicy.CanExecuteHttpCommand(GetAdminKeyHeader(ctx)))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return ctx.Response.WriteAsync(JsonConvert.SerializeObject(new { msg = "Forbidden" }));
                }

                List<object> commands = new();

                foreach (var command in CommandFactory.commands.Keys)
                {
                    Command? cmd = CommandFactory.CreateCommand(command, null!, Array.Empty<string>(), false);
                    if (cmd is not null)
                        commands.Add(new
                        {
                            name = command,
                            help = cmd.Help
                        });
                }

                return ctx.Response.WriteAsync(JsonConvert.SerializeObject(new { code = 0, msg = "OK", data = commands }));
            });

            app.MapPost("/api/AscNet/command/{command}", ([FromHeader] string authorization, [FromBody] ExecuteCommandBody? body, string command, HttpContext ctx) =>
            {
                ctx.Response.ContentType = "application/json; charset=utf-8";
                if (!AccountController.TryCheckSharedAuthRateLimit(ctx))
                {
                    ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    return ctx.Response.WriteAsync(JsonConvert.SerializeObject(new { msg = "Too many requests" }));
                }
                if (!PublicHostingPolicy.CanExecuteHttpCommand(GetAdminKeyHeader(ctx)))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return ctx.Response.WriteAsync(JsonConvert.SerializeObject(new { msg = "Forbidden" }));
                }

                Player? player = string.IsNullOrEmpty(authorization) ? null : Player.FromToken(authorization);
                if (player is null)
                {
                    ctx.Response.StatusCode = 401;
                    return ctx.Response.WriteAsync(JsonConvert.SerializeObject(new { msg = "Invalid token!" }));
                }

                Session? session = Server.Instance.SessionFromUID(player.PlayerData.Id);
                if (session is null)
                {
                    ctx.Response.StatusCode = 400;
                    return ctx.Response.WriteAsync(JsonConvert.SerializeObject(new { msg = "Player is offline!" }));
                }

                try
                {
                    Command? cmd = CommandFactory.CreateCommand(command, session, body?.Args ?? Array.Empty<string>());
                    if (cmd is null)
                    {
                        ctx.Response.StatusCode = 404;
                        return ctx.Response.WriteAsync(JsonConvert.SerializeObject(new { msg = "Command does not exists!" }));
                    }

                    if (!session.TryExecuteLocked(cmd.Execute))
                    {
                        ctx.Response.StatusCode = 400;
                        return ctx.Response.WriteAsync(JsonConvert.SerializeObject(new { msg = "Player is offline!" }));
                    }
                }
                catch (Exception ex)
                {
                    ctx.Response.StatusCode = 400;
                    string safeError = ex is CommandMessageCallbackException or ArgumentException
                        ? ex.Message
                        : ex.GetType().Name;
                    return ctx.Response.WriteAsync(JsonConvert.SerializeObject(new { msg = "Execution error!", err = safeError }));
                }

                return ctx.Response.WriteAsync(JsonConvert.SerializeObject(new { msg = "OK" }));
            });
        }
    }
}
