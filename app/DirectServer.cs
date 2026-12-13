using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace HarkDesktop;

// Seedha raasta (Tailscale/LAN), VAikalpik: config me DirectPort > 0 aur
// DirectToken ho tabhi chalta hai, warna kuch nahi (relay hi default hai).
// Helper HARKDESKTOP_DIRECT=http://<tailscale-ip>:<port> rakhe to command
// relay ki jagah seedha yahaan aata hai — badi file/screenshot tez.
// Wahi CommandHandler, wahi Pause/guard/lock jaanch; sirf raasta chhota.
// Token galat ho to 401, kuch nahi chalta. Bind sirf config wala pata
// (default 127.0.0.1) — khule internet par kabhi mat rakho.
public static class DirectServer
{
    public static void Start(Config cfg, ICommandExecutor handler)
    {
        if (cfg.DirectPort <= 0 || string.IsNullOrEmpty(cfg.DirectToken)) return;
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://{cfg.DirectBind}:{cfg.DirectPort}/");
        try { listener.Start(); }
        catch (Exception e)
        {
            Log.Write($"direct raasta nahi khula: {e.Message} (relay chal raha hai)");
            return;
        }
        Log.Write($"direct raasta chalu: {cfg.DirectBind}:{cfg.DirectPort}");
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { return; }
                _ = Task.Run(() => Handle(ctx, cfg, handler));
            }
        });
    }

    private static void Handle(HttpListenerContext ctx, Config cfg, ICommandExecutor handler)
    {
        try
        {
            var auth = ctx.Request.Headers["Authorization"] ?? "";
            if (auth != "Bearer " + cfg.DirectToken)
            {
                Reply(ctx, 401, new JsonObject { ["ok"] = false, ["error"] = "token galat" });
                return;
            }
            if (ctx.Request.Url?.AbsolutePath == "/health")
            {
                Reply(ctx, 200, new JsonObject
                {
                    ["ok"] = true,
                    ["features"] = new JsonArray("direct-route"),
                });
                return;
            }
            if (ctx.Request.Url?.AbsolutePath != "/command" || ctx.Request.HttpMethod != "POST")
            {
                Reply(ctx, 404, new JsonObject { ["ok"] = false, ["error"] = "raasta nahi hai" });
                return;
            }
            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            var body = JsonNode.Parse(reader.ReadToEnd()) as JsonObject
                ?? throw new CommandError("bad_args", "json body chahiye");
            var cmd = body["cmd"]?.GetValue<string>()
                ?? throw new CommandError("bad_args", "cmd chahiye");
            var args = body["args"] as JsonObject ?? new JsonObject();
            args["_route"] = "direct"; // raasta PC khud pakka likhta hai (hybrid)
            var result = handler.Execute(cmd, args);
            Reply(ctx, 200, new JsonObject { ["ok"] = true, ["result"] = result });
        }
        catch (CommandError e)
        {
            var data = e.Data2?.DeepClone() as JsonObject ?? new JsonObject();
            data["code"] = e.Code;
            Reply(ctx, 502, new JsonObject
            {
                ["ok"] = false, ["error"] = $"[{e.Code}] {e.Message}", ["result"] = data,
            });
        }
        catch (Exception e)
        {
            Log.Write($"direct command fail: {e.Message}");
            Reply(ctx, 500, new JsonObject { ["ok"] = false, ["error"] = e.Message });
        }
    }

    private static void Reply(HttpListenerContext ctx, int status, JsonObject body)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            ctx.Response.Close();
        }
        catch { /* dusri taraf band ho gaya */ }
    }
}
