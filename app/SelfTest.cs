using System.Diagnostics;
using System.Drawing;
using System.Text.Json.Nodes;

namespace HarkDesktop;

// HarkDesktop.exe --selftest : asli Windows par asli vyavhaar ki jaanch.
// GitHub Actions (windows-latest) har build par chalata hai; nateeja
// selftest.json me (naap ke saath). Exit code = fail ginati.
// Jo is mahaul me parkha hi nahi ja sakta wo "skip" — jhootha "pass" nahi.
public static class SelfTest
{
    private sealed class TestForm : Form
    {
        public readonly Button Btn = new() { Text = "Dabao", Left = 20, Top = 20, Width = 120, Height = 32 };
        public readonly TextBox Box = new() { Left = 20, Top = 70, Width = 240, Name = "naam", AccessibleName = "Naam" };
        public readonly Label Count = new() { Left = 160, Top = 26, Width = 120, Text = "0" };
        public int Clicks;

        public TestForm()
        {
            Text = "HarkSelfTest";
            Width = 420; Height = 220;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(120, 120);
            Btn.Click += (_, _) => { Clicks++; Count.Text = Clicks.ToString(); };
            Controls.AddRange(new Control[] { Btn, Box, Count });
        }
    }

    private static readonly JsonArray Results = new();
    private static int _fail;

    private static void Check(string name, Func<(bool Ok, string Detail)> test)
    {
        var sw = Stopwatch.StartNew();
        string status, detail;
        try
        {
            var (ok, d) = test();
            status = ok ? "pass" : "fail";
            detail = d;
        }
        catch (SkipException s) { status = "skip"; detail = s.Message; }
        catch (Exception e) { status = "fail"; detail = e.GetType().Name + ": " + e.Message; }
        if (status == "fail") _fail++;
        Results.Add(new JsonObject
        {
            ["test"] = name, ["status"] = status, ["detail"] = detail, ["ms"] = sw.ElapsedMilliseconds,
        });
        Application.DoEvents();
    }

    private sealed class SkipException : Exception { public SkipException(string m) : base(m) { } }

    public static int Run()
    {
        var total = Stopwatch.StartNew();
        var proc = Process.GetCurrentProcess();
        TestForm? form = null;
        var ready = new ManualResetEventSlim();
        var t = new Thread(() =>
        {
            form = new TestForm();
            form.Shown += (_, _) => ready.Set();
            Application.Run(form);
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        ready.Wait(10000);
        Thread.Sleep(500);

        // Ek dusri window saamne, taaki test window "background" ho.
        using var front = new Form { Text = "HarkFront", Width = 300, Height = 150, StartPosition = FormStartPosition.Manual, Location = new Point(700, 120) };
        front.Show();
        front.Activate();
        Native.SetForegroundWindow(front.Handle);
        for (var i = 0; i < 10; i++) { Application.DoEvents(); Thread.Sleep(50); }

        var cfg = new Config { Name = "selftest", AllowShell = false };
        var markers = 0;
        var handler = new CommandHandler(cfg, () => false, _ => { }, _ => { }, _ => { },
            (_, _, _) => Interlocked.Increment(ref markers));
        var formHandle = IntPtr.Zero;
        form!.Invoke(() => formHandle = form.Handle);
        JsonObject Cmd(string c, JsonObject a) => (JsonObject)handler.Execute(c, a);
        JsonObject W(JsonObject a) { a["window"] = "HarkSelfTest"; return a; }

        long screenMs = 0;
        Check("background screen: dhacha aata hai, khaali nahi", () =>
        {
            var sw = Stopwatch.StartNew();
            var r = Cmd("screen", W(new JsonObject()));
            screenMs = sw.ElapsedMilliseconds;
            var lines = (r["lines"] as JsonArray)!.Select(n => n!.GetValue<string>()).ToList();
            return (lines.Any(l => l.Contains("Dabao")), $"{lines.Count} lines, {screenMs}ms, background={r["background"]}");
        });

        Check("tap pattern se, bina focus chhine", () =>
        {
            var fgBefore = Native.GetForegroundWindow();
            Cmd("tap", W(new JsonObject { ["text"] = "Dabao" }));
            Thread.Sleep(300);
            var clicks = 0; form.Invoke(() => clicks = form.Clicks);
            var fgSame = Native.GetForegroundWindow() == fgBefore;
            return (clicks == 1 && fgSame, $"clicks={clicks}, focus same={fgSame}");
        });

        Check("duplicate-rok: wahi _rid dobara = dobara click nahi", () =>
        {
            var rid = "selftest-" + Guid.NewGuid().ToString("N")[..10];
            var a = Cmd("tap", W(new JsonObject { ["text"] = "Dabao", ["_rid"] = rid }));
            var b = Cmd("tap", W(new JsonObject { ["text"] = "Dabao", ["_rid"] = rid }));
            Thread.Sleep(300);
            var clicks = 0; form.Invoke(() => clicks = form.Clicks);
            var q = Outcomes.Query(rid);
            var unknown = Outcomes.Query("selftest-nahi-bheja");
            return (clicks == 2 && b["duplicate"]?.GetValue<bool>() == true
                    && q["outcome"]!.GetValue<string>() == "sent"
                    && unknown["outcome"]!.GetValue<string>() == "not_sent",
                $"clicks={clicks}, a.outcome={a["outcome"]}, dup={b["duplicate"]}, query={q["outcome"]}, anjaan={unknown["outcome"]}");
        });

        Check("type: value pattern, bina focus chhine", () =>
        {
            var s = Cmd("screen", W(new JsonObject()));
            var line = (s["lines"] as JsonArray)!.Select(n => n!.GetValue<string>())
                .FirstOrDefault(l => l.Contains("[edit]")) ?? throw new Exception("edit nahi mila");
            var r = line.Split(' ')[0];
            Cmd("type", W(new JsonObject { ["ref"] = r, ["text"] = "namaste" }));
            var text = ""; form.Invoke(() => text = form.Box.Text);
            return (text == "namaste", $"box=\"{text}\"");
        });

        Check("v0.6 type bina ref: akela editor value-set se (focus nahi chhina); keyboard bina ijazat mana", () =>
        {
            var fgBefore = Native.GetForegroundWindow();
            var r = Cmd("type", W(new JsonObject { ["text"] = "bina ref" }));
            var text = ""; form.Invoke(() => text = form.Box.Text);
            var fgSame = Native.GetForegroundWindow() == fgBefore;
            string code = "";
            try { Cmd("type", W(new JsonObject { ["text"] = "galat", ["keyboard"] = true })); }
            catch (CommandError e) { code = e.Code; }
            var text2 = ""; form.Invoke(() => text2 = form.Box.Text);
            WindowLeases.Reset();
            return (text == "bina ref" && r["verified"]?.GetValue<bool>() == true && fgSame
                    && code == "BACKGROUND_NEEDS_FOREGROUND" && text2 == "bina ref",
                $"box=\"{text}\", verified={r["verified"]}, method={r["method"]}, focus same={fgSame}, keyboard={code}");
        });

        Check("ijazat: malik ne Na kaha to kuch nahi", () =>
        {
            var answerer = Task.Run(async () =>
            {
                for (var i = 0; i < 50 && Permission.Pending == null; i++) await Task.Delay(50);
                Permission.Answer(0);
            });
            var yes = Permission.Request("selftest sawaal", "selftest", 5000);
            answerer.Wait();
            return (!yes && !Permission.LeaseActive, $"jawab={yes}");
        });

        long shotBytes = 0; int shotChunks = 0;
        Check("screenshot tukdon me + sha256 milta hai", () =>
        {
            var r = Cmd("screenshot", W(new JsonObject()));
            var id = r["shot_id"]!.GetValue<string>();
            shotChunks = r["chunks"]!.GetValue<int>();
            var all = new List<byte>(Convert.FromBase64String(r["base64"]!.GetValue<string>()));
            for (var i = 1; i < shotChunks; i++)
                all.AddRange(Convert.FromBase64String(ShotStore.Chunk(id, i)["base64"]!.GetValue<string>()));
            shotBytes = all.Count;
            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(all.ToArray())).ToLowerInvariant();
            var firstLen = r["base64"]!.GetValue<string>().Length;
            return (sha == r["sha256"]!.GetValue<string>() && firstLen <= 33000,
                $"{shotBytes} bytes, {shotChunks} tukde, pehla tukda {firstLen} base64 akshar");
        });

        long mapBytes = 0, mapMs = 0, mapMs2 = 0;
        Check("teesra raasta: Win32 naksha (bina tasveer)", () =>
        {
            var m = ScreenMap.Map(formHandle, useOcr: false);
            var lines = (m["lines"] as JsonArray)!.Select(n => n!.GetValue<string>()).ToList();
            var dabao = lines.FirstOrDefault(l => l.Contains("Dabao") && l.StartsWith("@w"));
            if (dabao == null) return (false, string.Join(" | ", lines));
            Cmd("tap", W(new JsonObject { ["ref"] = dabao.Split(' ')[0] }));
            Thread.Sleep(300);
            var clicks = 0; form.Invoke(() => clicks = form.Clicks);
            return (clicks == 3, $"{lines.Count} lines, ref={dabao.Split(' ')[0]}, posted click ke baad clicks={clicks}");
        });

        Check("teesra raasta: OCR naksha, screenshot se kitna halka", () =>
        {
            JsonObject m;
            try { m = ScreenMap.Map(formHandle); }
            catch (CommandError e) when (e.Code == "ocr_unavailable") { throw new SkipException(e.Message); }
            mapMs = m["ms"]!.GetValue<long>();
            mapBytes = System.Text.Encoding.UTF8.GetByteCount(m.ToJsonString());
            var m2 = ScreenMap.Map(formHandle);
            mapMs2 = m2["ms"]!.GetValue<long>();
            var lines = (m["lines"] as JsonArray)!.Select(n => n!.GetValue<string>()).ToList();
            var ocrHit = lines.Any(l => l.StartsWith("@o") && l.Contains("Dabao", StringComparison.OrdinalIgnoreCase));
            return (ocrHit && m2["unchanged"]!.GetValue<bool>(),
                $"{lines.Count} lines, {mapBytes} bytes, pehli baar {mapMs}ms, dobara (badlav nahi) {mapMs2}ms, OCR ne Dabao padha={ocrHit}");
        });

        Check("raasta-jaanch: bahar ke folder band", () =>
        {
            var bad = new[] { @"C:\Windows\System32\x.dll", PathGuard.DefaultInbox + @"\..\..\evil.txt" };
            var blocked = bad.Count(p => { try { PathGuard.Resolve(cfg, p, true); return false; } catch (CommandError) { return true; } });
            var good = PathGuard.Resolve(cfg, "report.txt", true);
            return (blocked == bad.Length && PathGuard.IsUnder(good, PathGuard.DefaultInbox), $"band={blocked}/{bad.Length}, theek={good}");
        });

        Check("insaan jaisa cursor raasta", () =>
        {
            var path = HumanPath.Build(new Point(100, 100), new Point(900, 500), 24, new Random(7));
            var ms = path.Sum(p => p.DelayMs);
            var end = path[^1].P;
            var straight = path.All(p => Math.Abs((p.P.Y - 100) * 800 - (p.P.X - 100) * 400) < 2000);
            return (end == new Point(900, 500) && ms is > 150 and < 1300 && !straight && path.Count > 10,
                $"{path.Count} kadam, {ms}ms, seedhi rekha nahi={!straight}");
        });

        Check("agent cursor dikhta aur pahunchta hai", () =>
        {
            using var ghost = new GhostCursor();
            ghost.GlideTo(new Point(400, 300));
            return (ghost.Visible && Math.Abs(ghost.Position.X - 400) <= 1, $"pos={ghost.Position}, visible={ghost.Visible}");
        });

        Check("window ke kinare agent ke rang ki line, bahar roshni nahi", () =>
        {
            using var glow = new WindowGlow();
            var ok = glow.Track(formHandle, "Hark kaam kar raha hai", Theme.AgentColor("selftest"));
            for (var i = 0; i < 6; i++) { Application.DoEvents(); Thread.Sleep(70); }
            var fr = Rectangle.Empty; form.Invoke(() => fr = form.Bounds);
            var encloses = glow.Bounds.Left >= fr.Left - 6 && glow.Bounds.Right <= fr.Right + 6 && glow.Bounds.Width >= fr.Width - 16;
            var r = (ok && glow.Visible && encloses, $"track={ok}, visible={glow.Visible}, glow={glow.Bounds}, window={fr}");
            glow.Stop();
            return r;
        });

        Check("Live panel khulta, focus nahi chheenta, sab hisse", () =>
        {
            var fgBefore = Native.GetForegroundWindow();
            Activity.SetPlan("selftest lakshya", "button dabana", "browser nahi chhoo raha", "phir type", "UIA pattern");
            using var panel = new ActivityPanel(() => true, () => false, () => { });
            panel.ShowAt(null);
            for (var i = 0; i < 8; i++) { Application.DoEvents(); Thread.Sleep(60); }
            using var bmp = new Bitmap(panel.Width, panel.Height);
            panel.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
            var colors = new HashSet<int>();
            for (var x = 0; x < bmp.Width; x += 7) for (var y = 0; y < bmp.Height; y += 7) colors.Add(bmp.GetPixel(x, y).ToArgb());
            var fgSame = Native.GetForegroundWindow() == fgBefore;
            return (panel.Visible && panel.Height > 200 && colors.Count > 20 && fgSame,
                $"h={panel.Height}, rang={colors.Count}, focus same={fgSame} (pehle \"{Native.WindowTitle(fgBefore)}\", ab \"{Native.WindowTitle(Native.GetForegroundWindow())}\")");
        });

        Check("bada jawab: chhote tukdon me, gzip + sha256 milta hai", () =>
        {
            var direct = Cmd("screen", W(new JsonObject())).ToJsonString();
            BigStore.InlineLimit = 200; // test window ka jawab chhota hai; asal seema 900 B
            JsonObject env;
            try { env = Cmd("screen", W(new JsonObject { ["_pieces"] = true })); }
            finally { BigStore.InlineLimit = 900; }
            if (env["_big"] == null) return (false, "lifafa nahi aaya: " + env.ToJsonString()[..Math.Min(200, env.ToJsonString().Length)]);
            var total = env["bytes"]!.GetValue<int>();
            var buf = new List<byte>();
            var calls = 0;
            while (buf.Count < total)
            {
                var p = Cmd("piece", new JsonObject { ["id"] = env["_big"]!.GetValue<string>(), ["offset"] = buf.Count, ["len"] = 700 });
                buf.AddRange(Convert.FromBase64String(p["b64"]!.GetValue<string>()));
                calls++;
            }
            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(buf.ToArray())).ToLowerInvariant();
            using var gz = new System.IO.Compression.GZipStream(new MemoryStream(buf.ToArray()), System.IO.Compression.CompressionMode.Decompress);
            using var sr = new StreamReader(gz);
            var back = JsonNode.Parse(sr.ReadToEnd())!.AsObject();
            var ok = sha == env["sha256"]!.GetValue<string>() && back["lines"] is JsonArray;
            return (ok, $"seedha {direct.Length} B, lifafa {env.ToJsonString().Length} B, gzip {total} B, {calls} tukde x700 B, sha256 mila={ok}");
        });

        Check("likhne ki lease: dusra agent usi window par = LEASE_BUSY", () =>
        {
            CommandHandler.ResetLeases();
            var first = Cmd("screen", W(new JsonObject { ["_agent"] = "AgentA" }));
            var dabao = (first["lines"] as JsonArray)!.Select(n => n!.GetValue<string>()).First(l => l.Contains("Dabao")).Split(' ')[0];
            Cmd("tap", W(new JsonObject { ["ref"] = dabao, ["_agent"] = "AgentA" }));
            try
            {
                Cmd("screen", W(new JsonObject { ["_agent"] = "AgentB" })); // padhna chalega
                Cmd("tap", W(new JsonObject { ["ref"] = dabao, ["_agent"] = "AgentB" }));
                return (false, "AgentB ka tap chal gaya — lease ne roka nahi");
            }
            catch (CommandError e) when (e.Code == "LEASE_BUSY")
            {
                var board = Cmd("board", new JsonObject { ["_agent"] = "AgentB", ["note"] = "A ka kaam khatam hone tak ruka" });
                var agents = (board["agents"] as JsonArray)!.Count;
                CommandHandler.ResetLeases();
                return (agents >= 2, $"B ka padhna chala, likhna roka: {e.Message[..Math.Min(70, e.Message.Length)]}…; board agents={agents}, notes={(board["notes"] as JsonArray)!.Count}");
            }
        });

        Check("panel: settings, tools scroll, aadha-bahar se narmi se wapas", () =>
        {
            for (var i = 0; i < 14; i++) Activity.AddTool("screen", $"tool {i}", 100 + i, true);
            Activity.SetAgent("AgentA"); Activity.SetPlan(null, "Notepad me likh raha", null, null, null);
            Activity.SetAgent("AgentB"); Activity.SetPlan(null, "Chrome padh raha", null, null, null);
            using var panel = new ActivityPanel(() => true, () => false, () => { });
            panel.ShowAt(null);
            for (var i = 0; i < 6; i++) { Application.DoEvents(); Thread.Sleep(50); }
            var outDir = Path.GetDirectoryName(Path.GetFullPath(Environment.GetEnvironmentVariable("HARK_SELFTEST_OUT") ?? "selftest.json"))!;
            void Save(string name)
            {
                using var b = new Bitmap(panel.Width, panel.Height);
                panel.DrawToBitmap(b, new Rectangle(0, 0, b.Width, b.Height));
                b.Save(Path.Combine(outDir, name), System.Drawing.Imaging.ImageFormat.Png);
            }
            Save("panel-live.png");
            var hLive = panel.Height;
            panel.ToolScroll = 5;
            for (var i = 0; i < 4; i++) { Application.DoEvents(); Thread.Sleep(40); }
            Save("panel-scroll.png");
            panel.SettingsOpen = true;
            for (var i = 0; i < 4; i++) { Application.DoEvents(); Thread.Sleep(40); }
            Save("panel-settings.png");
            var hSet = panel.Height;
            panel.SettingsOpen = false;
            var wa = Screen.FromControl(panel).WorkingArea;
            panel.Location = new Point(wa.Right - panel.Width / 2, wa.Bottom - 60);
            panel.SnapIntoView();
            var sw = Stopwatch.StartNew();
            while (panel.Snapping && sw.ElapsedMilliseconds < 2000) { Application.DoEvents(); Thread.Sleep(15); }
            var inside = wa.Contains(panel.Bounds) || (panel.Height > wa.Height && panel.Left >= wa.Left && panel.Right <= wa.Right);
            return (inside && hSet == hLive && hLive <= ActivityPanel.DefaultH, $"live h={hLive}, settings h={hSet} (sthir aakaar), aadha bahar se {sw.ElapsedMilliseconds} ms me andar={inside}");
        });

        Check("v0.6.5 panel sthir aakaar: kai agent par bhi bada nahi, andar scroll", () =>
        {
            for (var i = 0; i < 6; i++)
            {
                Activity.SetAgent($"ScrollAgent{i}");
                Activity.SetPlan($"lakshya {i}", $"kaam {i} chal raha hai thoda lamba varnan taaki card bade", null, "aage ka kadam", null);
            }
            using var panel = new ActivityPanel(() => true, () => false, () => { });
            panel.ShowAt(null);
            for (var i = 0; i < 6; i++) { Application.DoEvents(); Thread.Sleep(50); }
            var h = panel.Height;
            var content = panel.ContentHeight;
            panel.ScrollY = 300;
            for (var i = 0; i < 4; i++) { Application.DoEvents(); Thread.Sleep(40); }
            var outDir = Path.GetDirectoryName(Path.GetFullPath(
                Environment.GetEnvironmentVariable("HARK_SELFTEST_OUT") ?? "selftest.json"))!;
            using (var b = new Bitmap(panel.Width, panel.Height))
            {
                panel.DrawToBitmap(b, new Rectangle(0, 0, b.Width, b.Height));
                b.Save(Path.Combine(outDir, "panel-glass.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
            return (h <= ActivityPanel.DefaultH && content > h - 52 && panel.ScrollY > 0,
                $"panel h={h} (seema {ActivityPanel.DefaultH}), saamagri={content}, scroll={panel.ScrollY}");
        });

        Check("v0.6.5 malik agent wali khidki me bandi: Stop dabaye bina click/type roke", () =>
        {
            Cmd("plan", new JsonObject { ["_agent"] = "GuardAgent", ["doing"] = "guard parakh" });
            Agents.SetTarget("GuardAgent", 424242, "GuardWindow");
            var blocked = AgentGuard.BlockedAgent((IntPtr)424242);
            Agents.SetPaused("GuardAgent", true);
            var afterStop = AgentGuard.BlockedAgent((IntPtr)424242);
            Agents.SetPaused("GuardAgent", false);
            Agents.SetTarget("GuardAgent", 0, "");
            return (blocked == "GuardAgent" && afterStop == null,
                $"kaam par roka={blocked}, Stop ke baad khula={afterStop == null}");
        });

        Check("floating Pause button dikhta hai", () =>
        {
            using var fb = new FloatingButton(() => { }, _ => { }, new ContextMenuStrip());
            fb.ShowAt(new Point(50, 50));
            Application.DoEvents();
            return (fb.Visible && fb.Width == 64, $"visible={fb.Visible}");
        });

        Check("background app kholna: focus na chhine", () =>
        {
            var before = Native.GetForegroundWindow();
            if (before == IntPtr.Zero) throw new SkipException("is mahaul me koi foreground window hi nahi");
            var lr = QuietLaunch.Launch("notepad.exe");
            var (stayed, restored, win) = (lr.StayedBack, lr.Restored, lr.NewWindow);
            try
            {
                foreach (var p in Process.GetProcessesByName("notepad")) { try { p.Kill(); } catch { } }
            }
            catch { }
            return (stayed, $"focus bacha={stayed}, wapas laya={restored}, nayi window={(win != IntPtr.Zero)}");
        });

        // ---------- v0.6 ----------
        Check("v0.6 har agent ke apne ref: B ki screen A ke @e ko nahi badalti", () =>
        {
            WindowLeases.Reset();
            var a = Cmd("screen", W(new JsonObject { ["_agent"] = "RefA" }));
            var dabao = (a["lines"] as JsonArray)!.Select(n => n!.GetValue<string>()).First(l => l.Contains("Dabao")).Split(' ')[0];
            Cmd("screen", new JsonObject { ["window"] = "HarkFront", ["_agent"] = "RefB" }); // B dusri window padhta hai
            var before = 0; form.Invoke(() => before = form.Clicks);
            Cmd("tap", W(new JsonObject { ["ref"] = dabao, ["_agent"] = "RefA" }));
            Thread.Sleep(300);
            var after = 0; form.Invoke(() => after = form.Clicks);
            WindowLeases.Reset();
            return (after == before + 1, $"A ka {dabao} B ki screen ke baad bhi sahi button: clicks {before}->{after}");
        });

        Check("v0.6 malik ek agent roke, baaki chalein", () =>
        {
            Agents.SetPaused("RokaHua", true);
            string code = "";
            try { Cmd("tap", W(new JsonObject { ["text"] = "Dabao", ["_agent"] = "RokaHua" })); }
            catch (CommandError e) { code = e.Code; }
            var b0 = 0; form.Invoke(() => b0 = form.Clicks);
            Cmd("tap", W(new JsonObject { ["text"] = "Dabao", ["_agent"] = "ChaluAgent" }));
            Thread.Sleep(300);
            var b1 = 0; form.Invoke(() => b1 = form.Clicks);
            Agents.SetPaused("RokaHua", false);
            WindowLeases.Reset();
            return (code == "AGENT_PAUSED" && b1 == b0 + 1, $"roka hua={code}, dusra chala={b1 == b0 + 1}");
        });

        Check("v0.6.3 notify: khabar jaati hai, galat url rukta hai", () =>
        {
            var r = Cmd("notify", new JsonObject { ["title"] = "HarkDesktop", ["text"] = "selftest khabar", ["url"] = "https://example.com" });
            var code = "";
            try { Cmd("notify", new JsonObject { ["text"] = "x", ["url"] = "file:///c:/windows" }); }
            catch (CommandError e) { code = e.Code; }
            return (r["notified"]?.GetValue<bool>() == true && code == "bad_args", $"notified={r["notified"]}, galat-url={code}");
        });

        Check("v0.6.4 seedha raasta TcpListener: health, command, galat token 401", () =>
        {
            var dcfg = new Config
            {
                Name = "selftest-direct", DirectPort = 18791,
                DirectBind = "127.0.0.1", DirectToken = "selftest-token",
            };
            DirectServer.Start(dcfg, handler);
            Thread.Sleep(400);
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "selftest-token");
            var health = http.GetStringAsync("http://127.0.0.1:18791/health").GetAwaiter().GetResult();
            using var body = new System.Net.Http.StringContent(
                "{\"cmd\":\"status\",\"args\":{\"_agent\":\"DirectTest\"}}",
                System.Text.Encoding.UTF8, "application/json");
            var resp = http.PostAsync("http://127.0.0.1:18791/command", body).GetAwaiter().GetResult();
            var text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            using var bad = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            bad.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "galat");
            var badResp = bad.GetAsync("http://127.0.0.1:18791/health").GetAwaiter().GetResult();
            var board = Cmd("board", new JsonObject { ["_agent"] = "DirectTest" });
            var route = (board["agents"] as JsonArray)!
                .Select(n => n!.AsObject())
                .FirstOrDefault(a => a["agent"]?.GetValue<string>() == "DirectTest")?["route"]?.GetValue<string>();
            return (health.Contains("direct-route") && resp.IsSuccessStatusCode
                    && text.Contains(Program.Version)
                    && (int)badResp.StatusCode == 401 && route == "direct",
                $"health ok, command {(int)resp.StatusCode}, galat token {(int)badResp.StatusCode}, route={route}");
        });

        Check("v0.6.4 task list: plan se panel/board tak, tick ginti sahi", () =>
        {
            Cmd("plan", new JsonObject
            {
                ["_agent"] = "TaskAgent", ["doing"] = "task parakh",
                ["tasks"] = new JsonArray(
                    new JsonObject { ["text"] = "pehla kaam", ["done"] = true },
                    new JsonObject { ["text"] = "dusra kaam jo thoda lamba hai taaki wrap bhi parkha jaaye panel me", ["done"] = false },
                    new JsonObject { ["text"] = "teesra kaam", ["done"] = false }),
            });
            var board = Cmd("board", new JsonObject { ["_agent"] = "TaskAgent" });
            var me = (board["agents"] as JsonArray)!.Select(n => n!.AsObject())
                .First(a => a["agent"]?.GetValue<string>() == "TaskAgent");
            using var panel = new ActivityPanel(() => true, () => false, () => { });
            panel.ShowAt(null);
            for (var i = 0; i < 6; i++) { Application.DoEvents(); Thread.Sleep(50); }
            var outDir = Path.GetDirectoryName(Path.GetFullPath(
                Environment.GetEnvironmentVariable("HARK_SELFTEST_OUT") ?? "selftest.json"))!;
            using (var b = new Bitmap(panel.Width, panel.Height))
            {
                panel.DrawToBitmap(b, new Rectangle(0, 0, b.Width, b.Height));
                b.Save(Path.Combine(outDir, "panel-tasks.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
            return (me["tasks_total"]?.GetValue<int>() == 3
                    && me["tasks_done"]?.GetValue<int>() == 1 && panel.Visible,
                $"tasks {me["tasks_done"]}/{me["tasks_total"]}, panel h={panel.Height}");
        });

        Check("v0.6.3 gol Stop button khidki par dikhta hai", () =>
        {
            using var stop = new StopButton("selftest");
            Rectangle fr = Rectangle.Empty; form.Invoke(() => fr = form.Bounds);
            stop.Place(fr, paused: false);
            for (var i = 0; i < 4; i++) { Application.DoEvents(); Thread.Sleep(50); }
            var inside = fr.Contains(stop.Bounds.Location) || stop.Bounds.IntersectsWith(fr);
            var r = (stop.Visible && inside, $"visible={stop.Visible}, stop={stop.Bounds}, window={fr}");
            stop.HideButton();
            return r;
        });

        Check("v0.6 apna panel/Pause agent nahi dabata", () =>
        {
            using var panel = new ActivityPanel(() => true, () => false, () => { });
            panel.ShowAt(null);
            Application.DoEvents();
            lock (CommandHandler.OwnWindows) CommandHandler.OwnWindows.Add(panel.Handle);
            try
            {
                Cmd("tap", new JsonObject { ["window"] = "HarkDesktop — Live", ["text"] = "Pause" });
                return (false, "panel ka Pause dab gaya — galat");
            }
            catch (CommandError e) { return (e.Code is "GUARD_BLOCKED", e.Code); }
            finally { lock (CommandHandler.OwnWindows) CommandHandler.OwnWindows.Remove(panel.Handle); }
        });

        Check("v0.6 bada jawab v2: gine tukde + har tukde ka sha256 (desktop tasveer)", () =>
        {
            var env = Cmd("screenshot", new JsonObject { ["desktop"] = true, ["max_width"] = 1600, ["_pieces"] = true });
            if (env["_big"] == null) return (false, "lifafa nahi");
            var id = env["_big"]!.GetValue<string>();
            var chunks = env["chunks"]!.GetValue<int>();
            var buf = new List<byte>();
            for (var i = 0; i < chunks; i++)
            {
                var p = Cmd("piece", new JsonObject { ["id"] = id, ["seq"] = i });
                var part = Convert.FromBase64String(p["b64"]!.GetValue<string>());
                if (BigStore.Hex(System.Security.Cryptography.SHA256.HashData(part)) != p["sha256"]!.GetValue<string>()) return (false, $"tukda {i} sha galat");
                buf.AddRange(part);
            }
            using var gz = new System.IO.Compression.GZipStream(new MemoryStream(buf.ToArray()), System.IO.Compression.CompressionMode.Decompress);
            var shot = JsonNode.Parse(new StreamReader(gz).ReadToEnd())!.AsObject();
            var img = Convert.FromBase64String(shot["base64"]!.GetValue<string>());
            var ok = BigStore.Hex(System.Security.Cryptography.SHA256.HashData(img)) == shot["sha256"]!.GetValue<string>();
            return (ok && shot["desktop"]!.GetValue<bool>(), $"desktop {shot["width"]}x{shot["height"]}, jpeg {img.Length} B, {chunks} tukde, sha mila={ok}");
        });

        Check("v0.6 focus: jaanch ke baad hi 'saamne aayi'", () =>
        {
            var r = Cmd("focus_window", new JsonObject { ["title"] = "HarkSelfTest", ["_agent"] = "FocusAgent" });
            var fgOk = Native.GetForegroundWindow() == formHandle;
            FocusGuard.Bring(front.Handle);
            WindowLeases.Reset();
            return (r["verified"]?.GetValue<bool>() == true && fgOk, $"verified={r["verified"]}, asal foreground sahi={fgOk}");
        });

        Check("v0.6 khidki sajana: barabar, malik ki khidki apni jagah, focus nahi chheena", () =>
        {
            var keepBefore = front.Bounds;
            var r = Cmd("tile", new JsonObject { ["windows"] = new JsonArray("HarkSelfTest"), ["keep"] = "HarkFront" });
            WindowLeases.Reset();
            var keptOk = r["kept_unmoved"]!.GetValue<bool>();
            var placed = (r["tiled"] as JsonArray)!.All(x => x!["ok"]!.GetValue<bool>());
            return (keptOk && placed && r["focus_unchanged"]!.GetValue<bool>(), r.ToJsonString()[..Math.Min(220, r.ToJsonString().Length)]);
        });

        Check("v0.6 file path background me: focus na chhine (Explorer ke raaste nahi)", () =>
        {
            var before = Native.GetForegroundWindow();
            if (before == IntPtr.Zero) throw new SkipException("foreground window nahi");
            var f = Path.Combine(Path.GetTempPath(), "hark-selftest.txt");
            File.WriteAllText(f, "namaste");
            var lr = QuietLaunch.Launch(f);
            foreach (var p in Process.GetProcessesByName("notepad")) { try { p.Kill(); } catch { } }
            return (lr.StayedBack, $"method={lr.Method}, chheena={lr.Stolen} ({lr.StolenMs} ms), wapas={lr.Restored}, focus bacha={lr.StayedBack}");
        });

        Check("update: version tulna", () =>
            (SelfUpdater.IsNewer(new Version(9, 0, 0), Program.Version) && !SelfUpdater.IsNewer(new Version(0, 0, 1), Program.Version), "ok"));

        // Naap
        proc.Refresh();
        var exe = Environment.ProcessPath ?? "";
        var metrics = new JsonObject
        {
            ["version"] = Program.Version,
            ["exe_bytes"] = File.Exists(exe) ? new FileInfo(exe).Length : 0,
            ["working_set_mb"] = Math.Round(proc.WorkingSet64 / 1048576.0, 1),
            ["private_mb"] = Math.Round(proc.PrivateMemorySize64 / 1048576.0, 1),
            ["screen_ms"] = screenMs,
            ["screenshot_bytes"] = shotBytes,
            ["screenshot_chunks"] = shotChunks,
            ["map_bytes"] = mapBytes,
            ["map_ms_first"] = mapMs,
            ["map_ms_unchanged"] = mapMs2,
            ["total_ms"] = total.ElapsedMilliseconds,
        };
        var outPath = Environment.GetEnvironmentVariable("HARK_SELFTEST_OUT") ?? "selftest.json";
        var report = new JsonObject { ["failures"] = _fail, ["metrics"] = metrics, ["results"] = Results };
        File.WriteAllText(outPath, report.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        try { form.Invoke(() => form.Close()); } catch { }
        return _fail;
    }
}
