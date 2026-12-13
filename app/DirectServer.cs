using System.Net;
using System.Net.Sockets;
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
//
// v0.6.4: HttpListener hata diya. Tailscale IP par bind karne ke liye
// Windows urlacl anumati maangta tha, isliye port sun hi nahi raha tha
// (physical parakh me pakka). Ab TcpListener + chhota HTTP/1.1 server
// khud likha hai — aam adhikaar se khulta hai, koi anumati nahi chahiye.
public static class DirectServer
{
    private const int MaxHeaderBytes = 32 * 1024;
    private const int MaxBodyBytes = 64 * 1024 * 1024;

    public static void Start(Config cfg, ICommandExecutor handler)
    {
        if (cfg.DirectPort <= 0 || string.IsNullOrEmpty(cfg.DirectToken)) return;
        // v0.6.5: bind pata na mile (Tailscale band ho to uska IP PC par
        // hota hi nahi — physical parakh me yahi hua) to 0.0.0.0 par gir
        // jao, taaki Tailscale wapas aate hi raasta bina restart chale.
        // Token jaanch barkaraar hai; galat token par 401, kuch nahi chalta.
        TcpListener? listener = null;
        var bound = "";
        if (IPAddress.TryParse(cfg.DirectBind, out var bind))
        {
            try
            {
                listener = new TcpListener(bind, cfg.DirectPort);
                listener.Start();
                bound = cfg.DirectBind;
            }
            catch (Exception e)
            {
                Log.Write($"direct bind {cfg.DirectBind} nahi khula: {e.Message} — 0.0.0.0 par koshish");
                listener = null;
            }
        }
        else Log.Write($"direct bind \"{cfg.DirectBind}\" pata nahi hai — 0.0.0.0 par koshish");
        if (listener == null)
        {
            try
            {
                listener = new TcpListener(IPAddress.Any, cfg.DirectPort);
                listener.Start();
                bound = "0.0.0.0 (fallback)";
            }
            catch (Exception e)
            {
                Log.Write($"direct raasta nahi khula: {e.Message} (relay chal raha hai)");
                return;
            }
        }
        Log.Write($"direct raasta chalu: {bound}:{cfg.DirectPort} (TcpListener)");
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); }
                catch (Exception e)
                {
                    Log.Write($"direct raasta band: {e.Message} (relay chal raha hai)");
                    return;
                }
                _ = Task.Run(() => Handle(client, cfg, handler));
            }
        });
    }

    private static void Handle(TcpClient client, Config cfg, ICommandExecutor handler)
    {
        using (client)
        {
            _leftover = null; // pichhli connection ke bache byte isme na ghusein
            try
            {
                client.ReceiveTimeout = 30_000;
                client.SendTimeout = 120_000;
                using var stream = client.GetStream();

                // Header: \r\n\r\n tak padho (seema ke andar).
                var head = ReadUntil(stream, "\r\n\r\n"u8.ToArray(), MaxHeaderBytes);
                if (head == null) { Reply(stream, 400, Err("header adhoora")); return; }
                var lines = Encoding.ASCII.GetString(head).Split("\r\n");
                var parts = lines[0].Split(' ');
                if (parts.Length < 2) { Reply(stream, 400, Err("request line galat")); return; }
                var method = parts[0].ToUpperInvariant();
                var path = parts[1].Split('?')[0];
                string? auth = null;
                var length = 0;
                foreach (var line in lines.Skip(1))
                {
                    var colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    var name = line[..colon].Trim();
                    var value = line[(colon + 1)..].Trim();
                    if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) auth = value;
                    else if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(value, out length);
                    else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                             && value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                    {
                        Reply(stream, 411, Err("chunked body nahi chalta — Content-Length bhejo"));
                        return;
                    }
                }
                if (auth != "Bearer " + cfg.DirectToken)
                {
                    Reply(stream, 401, Err("token galat"));
                    return;
                }
                if (path == "/health")
                {
                    Reply(stream, 200, new JsonObject
                    {
                        ["ok"] = true,
                        ["features"] = new JsonArray("direct-route"),
                    });
                    return;
                }
                if (path != "/command" || method != "POST")
                {
                    Reply(stream, 404, Err("raasta nahi hai"));
                    return;
                }
                if (length < 0 || length > MaxBodyBytes)
                {
                    Reply(stream, 413, Err("body bahut badi"));
                    return;
                }
                var bodyBytes = ReadExact(stream, length);
                if (bodyBytes == null) { Reply(stream, 400, Err("body adhoori")); return; }
                var body = JsonNode.Parse(Encoding.UTF8.GetString(bodyBytes)) as JsonObject
                    ?? throw new CommandError("bad_args", "json body chahiye");
                var cmd = body["cmd"]?.GetValue<string>()
                    ?? throw new CommandError("bad_args", "cmd chahiye");
                var args = body["args"] as JsonObject ?? new JsonObject();
                args["_route"] = "direct"; // raasta PC khud pakka likhta hai (hybrid)
                var result = handler.Execute(cmd, args);
                Reply(stream, 200, new JsonObject { ["ok"] = true, ["result"] = result });
            }
            catch (CommandError e)
            {
                var data = e.Data2?.DeepClone() as JsonObject ?? new JsonObject();
                data["code"] = e.Code;
                TryReply(client, 502, new JsonObject
                {
                    ["ok"] = false, ["error"] = $"[{e.Code}] {e.Message}", ["result"] = data,
                });
            }
            catch (Exception e)
            {
                Log.Write($"direct command fail: {e.Message}");
                TryReply(client, 500, Err(e.Message));
            }
        }
    }

    private static JsonObject Err(string message) => new() { ["ok"] = false, ["error"] = message };

    // Marker milne tak padho; marker ke baad ke byte body ke ho sakte hain,
    // isliye poora buffer lautao aur header/body alag karo caller me nahi —
    // yahan sirf header chahiye, body alag se Content-Length se aati hai.
    // Dhyaan: ek hi packet me header+body aa sakta hai; bache byte kho na
    // jaayein isliye bacha hua hissa _leftover me rakho (per-connection).
    [ThreadStatic] private static byte[]? _leftover;

    private static byte[]? ReadUntil(NetworkStream stream, byte[] marker, int max)
    {
        var buf = new List<byte>();
        if (_leftover is { Length: > 0 }) { buf.AddRange(_leftover); _leftover = null; }
        var chunk = new byte[8192];
        while (true)
        {
            var at = IndexOf(buf, marker);
            if (at >= 0)
            {
                var head = buf.Take(at).ToArray();
                _leftover = buf.Skip(at + marker.Length).ToArray();
                return head;
            }
            if (buf.Count > max) return null;
            var n = stream.Read(chunk, 0, chunk.Length);
            if (n <= 0) return null;
            buf.AddRange(chunk.Take(n));
        }
    }

    private static byte[]? ReadExact(NetworkStream stream, int length)
    {
        var buf = new List<byte>(length);
        if (_leftover is { Length: > 0 }) { buf.AddRange(_leftover); _leftover = null; }
        var chunk = new byte[64 * 1024];
        while (buf.Count < length)
        {
            var n = stream.Read(chunk, 0, Math.Min(chunk.Length, length - buf.Count));
            if (n <= 0) return null;
            buf.AddRange(chunk.Take(n));
        }
        return buf.Take(length).ToArray();
    }

    private static int IndexOf(List<byte> buf, byte[] marker)
    {
        for (var i = 0; i + marker.Length <= buf.Count; i++)
        {
            var ok = true;
            for (var j = 0; j < marker.Length; j++)
                if (buf[i + j] != marker[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }

    private static void TryReply(TcpClient client, int status, JsonObject body)
    {
        try { Reply(client.GetStream(), status, body); }
        catch { /* dusri taraf band ho gaya */ }
    }

    private static void Reply(NetworkStream stream, int status, JsonObject body)
    {
        var payload = Encoding.UTF8.GetBytes(body.ToJsonString());
        var reason = status switch
        {
            200 => "OK", 400 => "Bad Request", 401 => "Unauthorized",
            404 => "Not Found", 411 => "Length Required",
            413 => "Payload Too Large", 500 => "Internal Server Error",
            502 => "Bad Gateway", _ => "Status",
        };
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json\r\n" +
            $"Content-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
        stream.Write(head, 0, head.Length);
        stream.Write(payload, 0, payload.Length);
        stream.Flush();
    }
}
