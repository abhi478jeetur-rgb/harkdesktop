using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace HarkDesktop;

// v0.6.6: direct route is ON by default (auto mode, Tailscale address only,
// random token, re-bound by a watchdog). The notes below are from v0.6.4/5.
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

    public const int AutoPort = 8791;
    private static readonly object Gate = new();
    private static TcpListener? _listener;
    private static string _bound = "", _mode = "off", _lastStart = "";
    private static Config? _cfg;

    public static void Start(Config cfg, ICommandExecutor handler)
    {
        _cfg = cfg;
        if (cfg.DirectPort > 0 && !string.IsNullOrEmpty(cfg.DirectToken)) { StartConfigured(cfg, handler); return; }
        if (!cfg.DirectAuto) return;
        // v0.6.6: direct route ON by default. Only on the Tailscale address
        // (never 0.0.0.0), random token, re-bound when Tailscale comes back.
        if (string.IsNullOrEmpty(cfg.DirectToken))
        {
            cfg.DirectToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            cfg.Save();
        }
        _mode = "auto";
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try { AutoTick(cfg, handler); } catch (Exception e) { Log.Write($"direct auto: {e.Message}"); }
                await Task.Delay(TimeSpan.FromSeconds(30));
            }
        });
    }

    // One watchdog step: find the Tailscale IP (start Tailscale if it is
    // off), and keep the listener bound to it.
    public static void AutoTick(Config cfg, ICommandExecutor handler)
    {
        var ip = Tailnet.Ipv4();
        if (ip == null)
        {
            var r = Tailnet.TryStart();
            if (r != null) { _lastStart = r; Log.Write($"tailscale start: {r}"); ip = Tailnet.WaitIpv4(TimeSpan.FromSeconds(15)); }
        }
        lock (Gate)
        {
            if (ip == null) { if (_listener != null) { _listener.Stop(); _listener = null; _bound = ""; } return; }
            if (_listener != null && _bound == ip) return;
            _listener?.Stop();
            try
            {
                var l = new TcpListener(IPAddress.Parse(ip), AutoPort);
                l.Start();
                _listener = l; _bound = ip;
                Log.Write($"direct route (auto) on {ip}:{AutoPort}");
                Listen(l, cfg, handler);
            }
            catch (Exception e) { _listener = null; _bound = ""; Log.Write($"direct auto bind {ip}: {e.Message}"); }
        }
    }

    // What the helper needs to use the direct route (sent only over the
    // already-authenticated relay/direct channel, via `direct_info`).
    public static JsonObject Info(bool withToken)
    {
        var cfg = _cfg;
        var port = cfg?.DirectPort > 0 ? cfg.DirectPort : AutoPort;
        string bound; lock (Gate) bound = _bound;
        var ip = Tailnet.Ipv4();
        var host = bound.Length > 0 && !bound.StartsWith("0.0.0.0") ? bound : ip;
        var res = new JsonObject
        {
            ["mode"] = _mode,
            ["listening"] = bound.Length > 0,
            ["bound"] = bound,
            ["port"] = port,
            ["url"] = host != null && bound.Length > 0 ? $"http://{host}:{port}" : null,
            ["tailscale"] = Tailnet.State(),
            ["tailscale_ip"] = ip,
            ["tailscale_last_start"] = _lastStart,
        };
        if (withToken && cfg != null && bound.Length > 0) res["token"] = cfg.DirectToken;
        return res;
    }

    private static void StartConfigured(Config cfg, ICommandExecutor handler)
    {
        _mode = "config";
        // v0.6.5: bind pata na mile (Tailscale band ho to uska IP PC par
        // hota hi nahi) to 0.0.0.0 par gir jao. v0.6.6: pehle Tailscale
        // chalu karne ki koshish. Token jaanch barkaraar; galat token = 401.
        TcpListener? listener = null;
        var bound = "";
        if (IPAddress.TryParse(cfg.DirectBind, out var bind))
        {
            if (cfg.DirectBind.StartsWith("100.") && Tailnet.Ipv4() == null)
            {
                _lastStart = Tailnet.TryStart() ?? "";
                if (_lastStart.Length > 0) { Log.Write($"tailscale start: {_lastStart}"); Tailnet.WaitIpv4(TimeSpan.FromSeconds(15)); }
            }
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
        lock (Gate) { _listener = listener; _bound = bound; }
        Log.Write($"direct raasta chalu: {bound}:{cfg.DirectPort} (TcpListener)");
        Listen(listener, cfg, handler);
    }

    private static void Listen(TcpListener listener, Config cfg, ICommandExecutor handler)
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); }
                catch (Exception e)
                {
                    Log.Write($"direct listener closed: {e.Message} (relay still works)");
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

// v0.6.6: Tailscale helper. Finds the 100.64.0.0/10 address and, when it is
// missing, tries to bring Tailscale up so the owner never has to touch it:
// start the service (works when allowed), then `tailscale up`. At most one
// try per 5 minutes; every outcome is logged and shown in `direct_info`.
public static class Tailnet
{
    private static DateTime _lastTry = DateTime.MinValue;

    public static string? Ipv4()
    {
        try
        {
            string? any = null;
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    var b = ua.Address.GetAddressBytes();
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || b[0] != 100 || (b[1] & 0xC0) != 64) continue;
                    var ip = ua.Address.ToString();
                    if ((ni.Name + ni.Description).Contains("Tailscale", StringComparison.OrdinalIgnoreCase)) return ip;
                    any ??= ip;
                }
            }
            return any;
        }
        catch { return null; }
    }

    public static string? WaitIpv4(TimeSpan max)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < max) { var ip = Ipv4(); if (ip != null) return ip; Thread.Sleep(1000); }
        return null;
    }

    public static string? Exe()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var p = Path.Combine(pf, "Tailscale", "tailscale.exe");
        if (File.Exists(p)) return p;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try { var c = Path.Combine(dir.Trim(), "tailscale.exe"); if (File.Exists(c)) return c; } catch { }
        }
        return null;
    }

    public static string State() => Ipv4() != null ? "up" : Exe() == null ? "not_installed" : "down";

    // null = nothing tried (up already, not installed, or tried < 5 min ago).
    public static string? TryStart()
    {
        if (Ipv4() != null) return null;
        var exe = Exe();
        if (exe == null) return null;
        if (DateTime.UtcNow - _lastTry < TimeSpan.FromMinutes(5)) return null;
        _lastTry = DateTime.UtcNow;
        var notes = new List<string>();
        var svc = Run("sc.exe", "query Tailscale", 5000);
        if (svc.Output.Contains("STOPPED"))
        {
            var st = Run("sc.exe", "start Tailscale", 10000);
            notes.Add(st.Code == 0 ? "service started" : $"service start failed ({st.Code}, needs admin?)");
            Thread.Sleep(3000);
        }
        var up = Run(exe, "up --timeout=15s", 25000);
        if (up.Output.Contains("authenticate", StringComparison.OrdinalIgnoreCase) || up.Output.Contains("login.tailscale", StringComparison.OrdinalIgnoreCase))
            notes.Add("tailscale up needs the owner to log in once");
        else if (up.Output.Contains("requires mentioning all", StringComparison.OrdinalIgnoreCase))
            notes.Add("tailscale up refused: this PC uses non-default flags; run `tailscale up <your flags>` once");
        else notes.Add(up.Code == 0 ? "tailscale up ok" : $"tailscale up exit {up.Code}: {Short(up.Output)}");
        return string.Join("; ", notes);
    }

    private static string Short(string s) { s = s.Replace('\r', ' ').Replace('\n', ' ').Trim(); return s.Length > 160 ? s[..160] : s; }

    private static (int Code, string Output) Run(string file, string args, int timeoutMs)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return (-1, "timeout"); }
            return (p.ExitCode, (o.Result + " " + e.Result).Trim());
        }
        catch (Exception ex) { return (-2, ex.Message); }
    }
}
