using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using System.Text.Json.Nodes;
using FlaUI.Core.AutomationElements;

namespace HarkDesktop;

// Relay se aaya har command yahan chalta hai.
// Kram: command/API pehle, tree ID-click phir, screenshot aakhiri.
// Har action ke jawab me taazi screen + diff — alag se screen maangna nahi.
public sealed class CommandHandler : ICommandExecutor
{
    private readonly Config _cfg;
    // Har agent ka apna reader: apne ref, apna diff.
    private readonly PerAgent<ScreenReader> _screens = new(() => new ScreenReader());
    private ScreenReader _screen => _screens.Current;
    private readonly Func<bool> _isPaused;
    private readonly Action<string> _onActivity; // tray icon rang + record
    private readonly Action<string> _onStart;    // glow + floating button on
    private readonly Action<string> _onEnd;      // glow band (1.5s baad)
    private readonly Action<int, int, bool> _onMarker; // click/type nishaan (x, y, typing)
    public Action<Point, int>? OnGlide;                  // agent cursor ko wahan chalao (rukta hai)
    public Action<string, bool>? OnNotify;               // tray khabar (text, galti?)
    public Action<string, string, string?>? OnToast;     // notify: (title, text, url?)
    private static readonly HashSet<string> WriteCmds = new()
    {
        "tap", "click", "type", "key", "scroll", "open_app", "shell", "batch", "workflow",
        "focus_window", "file_put", "file_get", "tile", "lock", "unlock", "vclick", "vtype",
    };
    private static readonly HashSet<string> ReadCmds = new()
    {
        "screen", "screenshot", "screenshot_chunk", "windows", "list_files", "wait_for", "outcome", "file_info", "map", "board",
    };

    public CommandHandler(Config cfg, Func<bool> isPaused, Action<string> onActivity,
        Action<string> onCommandStart, Action<string> onCommandEnd,
        Action<int, int, bool> onMarker)
    {
        _cfg = cfg;
        _isPaused = isPaused;
        _onActivity = onActivity;
        _onStart = onCommandStart;
        _onEnd = onCommandEnd;
        _onMarker = onMarker;
    }

    // Bada jawab relay me beech me girta hai (asli PC par naap: 1,369 byte ke
    // gunaank par toot). Naya helper `_pieces` bheje to har bada jawab gzip
    // karke PC par rakho, sirf chhota lifafa bhejo; helper gine hue tukde
    // (`piece` {id, seq}, har tukde ka sha256) kheenchta hai — gira tukda hi
    // dobara. Har command apne agent ke naam se chalta hai (AsyncLocal).
    public JsonNode Execute(string cmd, JsonObject args) =>
        Pipeline.Execute(cmd, args, WriteCmds, ExecuteCore);

    // Purane selftest/raaste ke liye.
    public static void ResetLeases() { WindowLeases.Reset(); WindowLocks.Reset(); }

    [ThreadStatic] private static bool _writing;

    // Har write se pehle: dusre ka LOCK hai to LOCKED_BY_OTHER (kaam nahi
    // hoga), phir 20 s wali lease. Lock lambi baant hai, lease pal-bhar ki.
    private static void ClaimWindow(IntPtr handle, string label)
    {
        WindowLocks.Check((long)handle, Agents.Current, label);
        WindowLeases.Claim((long)handle, Agents.Current, label);
    }

    // Foreground guard: malik haal me asli input de raha ho to agent saamne
    // wala kaam (focus/asli mouse-keyboard) na kare. Background raasta
    // (pattern/PostMessage) isse nahi rukta. force=true malik ki saaf
    // ijazat par hi (agent khud se na lagaye).
    [ThreadStatic] private static bool _fgGranted; // is command me malik ne ijazat di

    private static void GuardOwnerBusy(JsonObject args, string what)
    {
        if (_fgGranted || args["force"]?.GetValue<bool>() == true) return;
        var quietMs = Math.Clamp(args["owner_quiet_ms"]?.GetValue<int>() ?? ForegroundGuard.DefaultQuietMs, 0, 60000);
        var idle = OwnerActivity.IdleMs();
        if (ForegroundGuard.OwnerBusy(idle, quietMs))
            throw new CommandError("OWNER_BUSY",
                $"malik abhi khud kaam kar raha hai ({idle} ms pehle asli input) — {what} roka, " +
                "focus/cursor nahi chheena. Background raasta (pattern/vclick/vtype) chal sakta hai; " +
                $"ya {quietMs} ms shaanti ke baad dobara karo",
                new JsonObject { ["owner_idle_ms"] = idle, ["quiet_ms"] = quietMs });
    }

    // HarkDesktop ki apni khidkiyaan (panel, Pause, badge): agent inhe kabhi
    // nahi dabata — Pause/Update malik ke liye hain.
    public static readonly HashSet<IntPtr> OwnWindows = new();
    public static bool IsOwnWindow(IntPtr h) { lock (OwnWindows) return OwnWindows.Contains(h); }

    private JsonNode ExecuteCore(string cmd, JsonObject args, string agent)
    {
        // Raasta har command par likho — status/board/plan par bhi, warna
        // seedhe raaste se aaya status board par relay jaisa dikhta tha.
        if (args["_route"]?.GetValue<string>() is { } earlyRoute) Agents.SetRoute(agent, earlyRoute);
        if (cmd == "status") return Status(agent);
        // v0.6.6: how to reach this PC directly (Tailscale), for the helper.
        if (cmd == "direct_info") return DirectServer.Info(withToken: true);
        if (cmd is "board" or "agents")
        {
            if (args["note"]?.GetValue<string>() is { Length: > 0 } note)
                Agents.AddNote(agent, note);
            var board = Agents.BoardJson(agent);
            board["alerts"] = WindowWatch.Check(); // popup/bigad ki khabar
            return board;
        }
        // Agent apni soch batata hai — Pause me bhi chalta hai (sirf panel badalta hai).
        if (cmd is "plan" or "narrate") return Plan(args, agent);
        // Malik ko khabar: Pause me bhi jaaye (jawab taiyaar hai jaisi baat).
        if (cmd == "notify")
        {
            if (_cfg.BlockedAgents.Contains(agent, StringComparer.OrdinalIgnoreCase))
                throw new CommandError("AGENT_REVOKED", $"\"{agent}\" ka haath malik ne band kiya hai");
            return Notify(args, agent);
        }
        if (cmd == "screenshot_chunk")
            return ShotStore.Chunk(args["shot_id"]?.GetValue<string>() ?? "", args["index"]?.GetValue<int>() ?? -1);
        if (_cfg.BlockedAgents.Contains(agent, StringComparer.OrdinalIgnoreCase))
            throw new CommandError("AGENT_REVOKED", $"\"{agent}\" ka haath malik ne band kiya hai");
        if (_cfg.ReadOnly && !ReadCmds.Contains(cmd))
            throw new CommandError("READ_ONLY", "malik ne sirf-dekhna (read-only) chalu kiya hai — control band hai");
        Activity.SetAgent(agent);
        Agents.Touch(agent, cmd);
        if (args["_route"]?.GetValue<string>() is { } route) Agents.SetRoute(agent, route);
        var wasWriting = _writing;
        _writing = WriteCmds.Contains(cmd);
        try
        {
            return ExecuteInner(cmd, args, agent);
        }
        catch (CommandError e)
        {
            if (e.Code is "PERMISSION_TIMEOUT" or "UAC_PENDING" or "BACKGROUND_NEEDS_FOREGROUND" or "WRONG_WINDOW" or "FOCUS_FAILED")
                OnNotify?.Invoke($"{agent} atka: " + e.Message, true);
            throw;
        }
        finally { _writing = wasWriting; }
    }

    // Global Pause ya is agent ki Pause: dono "turant" — har akshar/kadam par jaancho.
    private void CheckPaused(string agent)
    {
        if (_isPaused())
            throw new CommandError("PAUSED", "PC par Pause chalu hai — tray se Resume karo");
        if (Agents.IsPaused(agent))
            throw new CommandError("AGENT_PAUSED",
                $"malik ne \"{agent}\" ko roka hai (baaki agent chal rahe hain) — panel par \"Chalao\" dabne tak ruko");
    }

    private JsonNode ExecuteInner(string cmd, JsonObject args, string agent)
    {
        _fgGranted = false;
        CheckPaused(agent);
        _onActivity(cmd);
        Log.Write($"command: {cmd}");
        _onStart(cmd);
        var watch = Stopwatch.StartNew();
        var ok = false;
        // Agent har command ke saath chhota "doing" bhi bhej sakta hai.
        if (args["doing"]?.GetValue<string>() is { } doingNow)
            Activity.SetPlan(null, doingNow, null, null, null);
        try
        {
            var result = cmd switch
            {
                "screen" => Screen(args),
                "map" => MapCmd(args),
                "tap" or "click" => Tap(args),
                "type" => Type(args),
                "key" => Key(args),
                "scroll" => Scroll(args),
                "screenshot" => Screenshot(args),
                "open_app" => OpenApp(args),
                "list_files" => ListFiles(args),
                "shell" => Shell(args),
                "wait_for" => WaitFor(args),
                "batch" or "workflow" => Batch(args),
                "windows" => Windows(),
                "focus_window" => FocusWindow(args),
                "file_put" => FileTransfer.Upload(_cfg, args, _onActivity),
                "file_get" => FileTransfer.Download(_cfg, args, _onActivity),
                "ask" => AskOwner(args),
                "file_info" => FileInfoCmd(args),
                "tile" => Tile(args),
                "lock" => LockCmd(args, agent),
                "unlock" => UnlockCmd(args, agent),
                "vclick" => VirtualClick(args),
                "vtype" => VirtualType(args),
                _ => throw new CommandError("unknown_cmd", $"ye command nahi hai: {cmd}"),
            };
            ok = true;
            return result;
        }
        finally
        {
            Activity.AddTool(cmd, ToolDetail(cmd, args), watch.ElapsedMilliseconds, ok);
            _onEnd(cmd);
        }
    }

    // Panel ke liye ek line: command kis cheez par chala.
    private static string ToolDetail(string cmd, JsonObject args)
    {
        string? S(string k) => args[k] is JsonValue v && v.TryGetValue<string>(out var x) ? x : null;
        return cmd switch
        {
            "tap" or "click" => S("text") ?? S("id") ?? (args["x"] != null ? $"({args["x"]}, {args["y"]})" : ""),
            "type" => S("text") is { } t ? $"\"{(t.Length > 30 ? t[..30] + "…" : t)}\"" : "",
            "key" => S("keys") ?? S("key") ?? "",
            "shell" => S("command") ?? "",
            "open_app" => S("name") ?? S("path") ?? "",
            "list_files" => S("path") ?? "",
            "wait_for" => S("text") ?? "",
            "batch" or "workflow" => $"{(args["steps"] as JsonArray)?.Count ?? 0} kadam",
            "lock" or "unlock" => S("window") ?? S("process") ?? "",
            "vclick" => S("text") ?? S("ref") ?? "",
            "vtype" => S("text") is { } vt ? $"\"{(vt.Length > 30 ? vt[..30] + "…" : vt)}\"" : "",
            _ => S("window") ?? S("process") ?? "",
        };
    }

    private JsonObject Plan(JsonObject args, string agent)
    {
        string? S(string k) => args[k]?.GetValue<string>();
        if (args["clear"]?.GetValue<bool>() == true) { Agents.ClearPlan(agent); Activity.Clear(); }
        Activity.SetAgent(agent);
        Activity.SetPlan(S("goal"), S("doing"), S("not_doing"), S("next"), S("using"));
        // Task list: [{text, done}] — panel me tick/cross, kitne bache dikhe.
        if (args["tasks"] is JsonArray taskArr)
        {
            var tasks = new List<(string, bool)>();
            foreach (var node in taskArr)
            {
                if (node is JsonObject t && t["text"]?.GetValue<string>() is { Length: > 0 } text)
                    tasks.Add((text, t["done"]?.GetValue<bool>() == true));
                else if (node?.GetValue<string>() is { Length: > 0 } plain)
                    tasks.Add((plain, false));
            }
            Agents.SetTasks(agent, tasks);
        }
        if (args["done"]?.GetValue<bool>() == true)
            OnNotify?.Invoke($"{agent}: kaam khatam — " + (S("doing") ?? Agents.Get(agent)?.Goal ?? ""), false);
        if (args["stuck"]?.GetValue<bool>() == true)
            OnNotify?.Invoke($"{agent} atka: " + (S("not_doing") ?? S("doing") ?? ""), true);
        return new JsonObject
        {
            ["ok"] = true,
            ["agent"] = agent,
            ["note"] = $"panel par \"{agent}\" ke apne hisse me dikh raha hai",
        };
    }

    // Windows notification: title/text, click par url khule (sirf http/https).
    private JsonObject Notify(JsonObject args, string agent)
    {
        string? S(string k) => args[k]?.GetValue<string>();
        var text = (S("text") ?? S("message") ?? "").Trim();
        if (text.Length == 0) throw new CommandError("bad_args", "notify ke liye text chahiye");
        if (text.Length > 300) text = text[..299] + "…";
        var title = (S("title") ?? "HarkDesktop").Trim();
        if (title.Length > 80) title = title[..80];
        var url = S("url")?.Trim();
        if (url is { Length: > 0 } && !(url.StartsWith("https://") || url.StartsWith("http://")))
            throw new CommandError("bad_args", "notify url sirf http/https ho sakta hai");
        OnToast?.Invoke(title, text, string.IsNullOrEmpty(url) ? null : url);
        Log.Write($"notify ({agent}): {title} — {text}");
        return new JsonObject { ["ok"] = true, ["notified"] = true, ["agent"] = agent };
    }

    private JsonObject Status(string agent) => new()
    {
        ["name"] = _cfg.Name,
        ["agent"] = agent,
        ["agent_paused"] = Agents.IsPaused(agent),
        ["agents_active"] = Agents.Active().Count,
        ["features"] = new JsonArray("pieces-v2", "parallel", "leases", "board", "agent-pause",
            "verified-focus", "verified-type", "ocr-verify", "uwp-inner", "tile", "desktop-shot",
            "window-lock", "virtual-input", "foreground-guard", "popup-alerts",
            "direct-route", "fast-screenshot", "hybrid-route", "notify",
            "dark-glass-panel", "agent-border", "stop-button", "task-list", "direct-tcp",
            "glass-panel-v2", "panel-scroll", "direct-fallback",
            "smooth-cursor", "verified-click", "chromium-a11y", "front-only-overlays", "direct-auto", "window-screenshot"),
        ["locks"] = new JsonArray(WindowLocks.Snapshot().Select(l => (JsonNode)new JsonObject
        {
            ["window"] = l.Label, ["holder"] = l.Agent, ["handle"] = l.Handle,
            ["seconds_left"] = l.SecondsLeft,
        }).ToArray()),
        ["owner_idle_ms"] = OwnerActivity.IdleMs(),
        ["kind"] = "desktop",
        ["os"] = Environment.OSVersion.VersionString,
        ["paused"] = _isPaused(),
        ["shell_allowed"] = _cfg.AllowShell,
        ["locked"] = Native.IsLocked(),
        ["version"] = Program.Version,
        // Background chaal: window/process do to pattern se bina focus chhine.
        ["background"] = "pattern",
        ["panel"] = "plan command se goal/doing/not_doing/next/using/tasks bhejo (tasks: [{text, done}])",
        ["alerts"] = WindowWatch.Check(),
    };

    private void EnsureUsable(ScreenReader.Snapshot snap)
    {
        if (Native.IsLocked())
            throw new CommandError("LOCKED", "PC lock hai — screen khule bina haath nahi chalega");
        if (Native.IsElevated(snap.Pid))
            throw new CommandError("ELEVATION_REQUIRED",
                $"\"{snap.Title}\" admin mode me khula hai — aam adhikaar se us par haath nahi chalega");
    }

    // Background chaal: args me window/process do to kaam usi window par
    // hoga — saamne laye bina, cursor/focus chhine bina (pattern se).
    // Na do to saamne wali window (purana tareeka).
    private (ScreenReader.Snapshot Snap, bool Background) CaptureTarget(JsonObject args)
    {
        var title = args["window"]?.GetValue<string>();
        var process = args["process"]?.GetValue<string>();
        if (title == null && process == null)
        {
            var fg = Native.GetForegroundWindow();
            var (_, fgProc) = Native.WindowProcess(fg);
            Activity.SetTarget(fg, fgProc, Native.WindowTitle(fg));
            if (_writing) { GuardOwn(fg); ClaimWindow(fg, Native.WindowTitle(fg)); }
            return (_screen.Capture(), false);
        }
        var match = FindWindow(title, process);
        Activity.SetTarget(match.Handle, match.Process, match.Title);
        if (_writing) { GuardOwn(match.Handle); ClaimWindow(match.Handle, match.Title); }
        var snap = _screen.CaptureWindow(match.Handle);
        return (snap, match.Handle != Native.GetForegroundWindow());
    }

    private static void GuardOwn(IntPtr h)
    {
        if (IsOwnWindow(h))
            throw new CommandError("GUARD_BLOCKED",
                "ye HarkDesktop ka apna panel/Pause hai — Pause/Update malik ke liye hain, agent inhe nahi dabata");
    }

    // Window naam/process se. Na mile to saaf error + abhi ki suchi (parallel
    // me koi window band ho jaye to agent suchi dekh kar aage badhe).
    private static Native.WindowInfo FindWindow(string? title, string? process)
    {
        var all = Native.VisibleWindows();
        var match = all.FirstOrDefault(w =>
            (title == null || w.Title.Contains(title, StringComparison.OrdinalIgnoreCase)) &&
            (process == null || w.Process.Equals(process, StringComparison.OrdinalIgnoreCase)));
        if (match != null) return match;
        throw new CommandError("not_found",
            "is naam ki window nahi mili (shayad band ho gayi) — neeche abhi ki suchi hai, usse aage badho",
            new JsonObject
            {
                ["windows"] = new JsonArray(all.Take(40).Select(w => (JsonNode)new JsonObject
                    { ["title"] = w.Title, ["process"] = w.Process }).ToArray()),
            });
    }

    // Mouse/keyboard ka raasta: sirf malik ki ijazat se (panel par Haan/Na).
    // Ijazat mili to window saamne, aur JAANCH ke baad hi "saamne aayi".
    private void GainForeground(ScreenReader.Snapshot snap, string what, JsonObject args)
    {
        if (!(args["allow_foreground"]?.GetValue<bool>() ?? false)) NeedForeground(what);
        GuardOwnerBusy(args, what); // malik vyast ho to ijazat ka popup bhi na dikhao
        var agent = Agents.Current;
        Activity.SetPlan(null, null, $"Ijazat ka intezaar: {what}", null, null);
        if (!Permission.Request($"{what} — iske liye \"{snap.Title}\" ko kuch pal saamne laana hoga aur asli mouse/keyboard chalega.", agent))
            throw new CommandError("PERMISSION_DENIED", "malik ne mana kiya — kuch nahi chhua");
        _fgGranted = true;
        if (!FocusGuard.Bring(snap.Handle))
        {
            var fg = Native.GetForegroundWindow();
            throw new CommandError("FOCUS_FAILED",
                $"\"{snap.Title}\" saamne nahi aayi (Windows ne roka; abhi saamne \"{Native.WindowTitle(fg)}\" hai) — kuch type/click nahi kiya");
        }
    }

    private JsonObject FileInfoCmd(JsonObject args)
    {
        var path = PathGuard.Resolve(_cfg, args["path"]?.GetValue<string>(), forWrite: false);
        var fi = new FileInfo(path);
        if (!fi.Exists) throw new CommandError("not_found", $"file nahi mili: {path}");
        return new JsonObject { ["path"] = path, ["size"] = fi.Length, ["modified"] = fi.LastWriteTime.ToString("o") };
    }

    private JsonObject AskOwner(JsonObject args)
    {
        var q = args["question"]?.GetValue<string>() ?? throw new CommandError("bad_args", "question chahiye");
        var yes = Permission.Request(q.Length > 200 ? q[..200] : q, Agents.Current);
        return new JsonObject { ["answer"] = yes ? "haan" : "na" };
    }

    private void Glide(int x, int y, int width = 24)
    {
        try { OnGlide?.Invoke(new Point(x, y), width); } catch { }
    }

    private static void NeedForeground(string what) =>
        throw new CommandError("BACKGROUND_NEEDS_FOREGROUND",
            $"{what} background me pattern se nahi hua — mouse/keyboard lagega, " +
            "jo user ka cursor/focus chheenega. Ya to allow_foreground=true bhejo " +
            "(user se poochh kar), ya window ko saamne laakar (focus_window) phir karo");

    private JsonObject Screen(JsonObject args)
    {
        var (snap, background) = CaptureTarget(args);
        var json = _screen.ScreenJson(snap);
        json["background"] = background;
        // Teesra raasta apne aap: dhacha khaali YA bahut chhota (sirf frame:
        // Minimize/Close/System) ho to PC par hi OCR naksha bhi. Screenshot aakhir me.
        var tiny = snap.Lines.Count == 0 || TreeHeuristics.IsTiny(snap.Lines, snap.Title);
        if (tiny && !(args["no_map"]?.GetValue<bool>() ?? false))
        {
            json["tree_tiny"] = snap.Lines.Count > 0;
            try { json["map"] = ScreenMap.Map(snap.Handle); }
            catch (CommandError e) { json["map_error"] = $"[{e.Code}] {e.Message}"; }
        }
        return json;
    }

    private JsonObject MapCmd(JsonObject args)
    {
        IntPtr handle;
        if (args["window"] == null && args["process"] == null) handle = Native.GetForegroundWindow();
        else handle = FindWindow(args["window"]?.GetValue<string>(), args["process"]?.GetValue<string>()).Handle;
        var (_, proc) = Native.WindowProcess(handle);
        if (Guard.IsBlocked(proc, Native.WindowTitle(handle)) || Guard.IsUac(proc))
            throw new CommandError("GUARD_BLOCKED", "is window ka naksha nahi banega (suraksha rok)");
        return ScreenMap.Map(handle, args["ocr"]?.GetValue<bool>() ?? true);
    }

    // Action ke baad screen ke settle hone ka intezaar, phir taaza dhacha.
    // Background kaam ke baad usi window ka dhacha aata hai, saamne wali ka nahi.
    private JsonObject AfterAction(string note, IntPtr targetHandle = default)
    {
        Thread.Sleep(450);
        try
        {
            var snap = targetHandle != IntPtr.Zero
                ? _screen.CaptureWindow(targetHandle)
                : _screen.Capture();
            var json = _screen.ScreenJson(snap);
            json["note"] = note;
            if (targetHandle != IntPtr.Zero)
                json["background"] = targetHandle != Native.GetForegroundWindow();
            return json;
        }
        catch (CommandError e)
        {
            return new JsonObject { ["note"] = note, ["screen_error"] = e.Message, ["code"] = e.Code };
        }
    }

    private JsonObject Tap(JsonObject args)
    {
        var (snap, background) = CaptureTarget(args);
        EnsureUsable(snap);
        AutomationElement? el = null;
        if (args["ref"]?.GetValue<string>() is string mapRef && ScreenMap.IsMapRef(mapRef))
        {
            // OCR/Win32 ref: click se pehle jagah ki dobara jaanch (window hili?
            // naksha purana? us jagah ab wahi cheez hai?). Na mile to taaza naksha
            // ke saath saaf error — andha click kabhi nahi.
            var item = ScreenMap.Verify(mapRef, snap.Handle);
            var b = item.Bounds;
            var mx = b.Left + b.Width / 2; var my = b.Top + b.Height / 2;
            Glide(mx, my, Math.Max(8, Math.Min(b.Width, b.Height)));
            var res = PointerClick(snap, background, mx, my, args["right"]?.GetValue<bool>() ?? false, $"{mapRef} (\"{item.Text}\") par click", args);
            res["verified_target"] = item.How;
            return res;
        }
        if (args["ref"]?.GetValue<string>() is string refName) el = _screen.ResolveRef(refName, snap.Handle);
        else if (args["text"]?.GetValue<string>() is string text)
        {
            el = _screen.FindByText(snap, text)
                ?? throw new CommandError("not_found", $"\"{text}\" screen par nahi mila");
        }
        var right = args["right"]?.GetValue<bool>() ?? false;
        if (el != null)
        {
            var name = SafeName(el);
            var rect = el.BoundingRectangle;
            var cx = (int)(rect.Left + rect.Width / 2);
            var cy = (int)(rect.Top + rect.Height / 2);
            Glide(cx, cy, (int)Math.Max(8, Math.Min(rect.Width, rect.Height)));
            var r0 = new Rectangle((int)rect.Left, (int)rect.Top, (int)rect.Width, (int)rect.Height);
            return VerifiedClick(snap, background, cx, cy, right, $"\"{name}\" par click", args, el, r0);
        }
        if (args["x"] != null && args["y"] != null)
        {
            var x = args["x"]!.GetValue<int>();
            var y = args["y"]!.GetValue<int>();
            // Coordinate bhi usi window ke andar hona chahiye.
            if (Native.GetWindowRectPublic(snap.Handle, out var wr) && !wr.Contains(x, y))
                throw new CommandError("OUT_OF_WINDOW", $"({x},{y}) \"{snap.Title}\" ke bahar hai — click nahi kiya");
            Glide(x, y);
            return PointerClick(snap, background, x, y, right, "coordinate click", args);
        }
        throw new CommandError("bad_args", "tap ke liye ref, text ya x/y chahiye");
    }

    private JsonObject PointerClick(ScreenReader.Snapshot snap, bool background,
        int x, int y, bool right, string what, JsonObject args) =>
        VerifiedClick(snap, background, x, y, right, what, args, null, new Rectangle(x - 12, y - 12, 24, 24));

    // v0.6.6 click engine (see ClickEngine.cs): UIA first (after waking
    // Chromium accessibility), then a posted click, then -- only with the
    // owner's permission -- a real foreground click that gives focus back.
    // Each step is checked; the answer says which step worked and why, or
    // verified=false with every attempt listed. Never a fake "done".
    private JsonObject VerifiedClick(ScreenReader.Snapshot snap, bool background, int x, int y, bool right,
        string what, JsonObject args, AutomationElement? el, Rectangle target)
    {
        var h = snap.Handle;
        var chromium = ChromiumA11y.IsChromiumTree(h);
        if (chromium) ChromiumA11y.Wake(h);
        var fgBefore = Native.GetForegroundWindow();
        var before = ClickEngine.Capture(h, target);
        var winsBefore = ClickEngine.AppWindows(snap.Pid);
        var treeUseful = !TreeHeuristics.IsTiny(snap.Lines, snap.Title);
        var linesBefore = snap.Lines.Select(StripRef).ToHashSet();
        var attempts = new JsonArray();
        string? winner = null, evidence = null;

        bool Step(string method, bool hoverPossible, Func<bool> run)
        {
            CheckPaused(Agents.Current);
            var ran = false;
            try { ran = run(); } catch (Exception e) { Log.Write($"click step {method}: {e.Message}"); }
            if (!ran) { attempts.Add(new JsonObject { ["method"] = method, ["ran"] = false }); return false; }
            _onMarker(x, y, false);
            var (ok, ev) = Observe(h, snap, before, winsBefore, linesBefore, treeUseful, hoverPossible);
            attempts.Add(new JsonObject { ["method"] = method, ["ran"] = true, ["verified"] = ok, ["evidence"] = ev });
            if (ok) { winner = method; evidence = ev; }
            else evidence ??= ev;
            return ok;
        }

        // 1. UIA (no cursor, no focus). For OCR/x,y clicks find the element under the point.
        if (!right)
        {
            el ??= ClickEngine.ElementAt(h, x, y);
            if (el != null)
            {
                var act = ClickEngine.Actionable(el);
                if (Step("uia-invoke", false, () => ClickEngine.Invoke(act))
                    || Step("uia-default-action", false, () => ClickEngine.DefaultAction(act))
                    || Step("uia-pattern", false, () => ClickEngine.OtherPattern(act)))
                    return ClickResult(snap, background, fgBefore, what, winner!, evidence!, attempts);
            }
        }
        // 2. Posted click to the deepest child, own client coords.
        string postWhy = "";
        if (Step(chromium ? "posted-chromium" : "posted", true, () =>
            {
                var (ok, why, _) = BackgroundInput.ClickEx(h, x, y, right, allowChromium: true);
                postWhy = why;
                return ok;
            }))
            return ClickResult(snap, background, fgBefore, what, winner!, evidence!, attempts);
        // A plain Win32 window takes posted clicks; if it ran there, a second
        // (real) click could do the action twice -- stop and report honestly.
        var postedRan = attempts.Any(a => a!["method"]!.GetValue<string>() == "posted" && a["ran"]!.GetValue<bool>());
        // 3. Controlled foreground click: owner permission, lease/lock already
        //    claimed by CaptureTarget, owner-busy guard, focus given back.
        if (!postedRan && (args["allow_foreground"]?.GetValue<bool>() ?? false))
        {
            GainForeground(snap, what + (postWhy.Length > 0 ? $" ({postWhy})" : ""), args);
            Step("foreground-mouse", true, () =>
            {
                lock (InputGate.Lock)
                {
                    CheckPaused(Agents.Current);
                    if (Native.GetForegroundWindow() != h)
                        throw new CommandError("WRONG_WINDOW", "click se pehle window badal gayi — click nahi kiya");
                    Input.Click(x, y, right);
                }
                return true;
            });
            if (background && fgBefore != IntPtr.Zero && fgBefore != h)
            {
                var back = FocusGuard.Restore(fgBefore);
                attempts.Add(new JsonObject { ["method"] = "focus-restored", ["ran"] = true, ["verified"] = back });
            }
            if (winner != null) return ClickResult(snap, background, fgBefore, what, winner, evidence!, attempts);
        }
        var res = AfterAction($"{what}: click bheja par asar pakka nahi hua", h);
        res["verified"] = false;
        res["code"] = "CLICK_NOT_VERIFIED";
        res["evidence"] = evidence ?? "no step could run";
        res["attempts"] = attempts;
        res["note"] = postedRan
            ? "posted click sent, but no change was seen. It may have had no visible effect -- read the screen before trying again; do not blindly repeat."
            : (args["allow_foreground"]?.GetValue<bool>() ?? false)
                ? "every method was tried and no change was seen -- read the screen before trying again."
                : "background methods showed no change. The next step is a real (foreground) click: resend with allow_foreground=true (asks the owner).";
        return res;
    }

    private (bool Ok, string Evidence) Observe(IntPtr h, ScreenReader.Snapshot snap, ClickEngine.Sig? before,
        HashSet<IntPtr> winsBefore, HashSet<string> linesBefore, bool treeUseful, bool hoverPossible)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var last = "no-change-seen";
        while (true)
        {
            Thread.Sleep(sw.ElapsedMilliseconds < 300 ? 150 : 250);
            var newWin = ClickEngine.AppWindows(snap.Pid).Except(winsBefore).Any();
            var (outside, inside) = before != null ? ClickEngine.Changed(before, h) : (0, 0);
            var tree = false;
            if (treeUseful && (outside > 0 || inside > 0 || before == null || sw.ElapsedMilliseconds > 600))
            {
                try
                {
                    var now = _screen.CaptureWindow(h).Lines.Select(StripRef).ToHashSet();
                    tree = !now.SetEquals(linesBefore);
                }
                catch { }
            }
            var (ok, ev) = ClickEvidence.Judge(new ClickEvidence.Signal(tree, newWin, outside, inside, false));
            if (!ok && !hoverPossible && inside >= 2) (ok, ev) = (true, $"control-changed {inside:0.0}%");
            if (ok) return (true, ev);
            last = ev;
            if (sw.ElapsedMilliseconds > 1100) return (false, last);
        }
    }

    private JsonObject ClickResult(ScreenReader.Snapshot snap, bool background, IntPtr fgBefore, string what,
        string method, string evidence, JsonArray attempts)
    {
        // Background work: some apps pull themselves to the front on Invoke.
        // Give the owner's window back (a new window of the app still counts
        // as evidence above, it was seen before this).
        if (background && fgBefore != IntPtr.Zero && Native.GetForegroundWindow() != fgBefore)
        {
            Thread.Sleep(60);
            attempts.Add(new JsonObject { ["method"] = "focus-restored", ["ran"] = true, ["verified"] = FocusGuard.Restore(fgBefore) });
        }
        var res = AfterAction($"{what} ho gaya ({method}, verified: {evidence})", snap.Handle);
        res["verified"] = true;
        res["method"] = method;
        res["evidence"] = evidence;
        res["attempts"] = attempts;
        if (background) res["focus_kept"] = Native.GetForegroundWindow() == fgBefore;
        return res;
    }

    private static string StripRef(string line)
    {
        var i = line.IndexOf(' ');
        return i > 0 && line.StartsWith('@') ? line[(i + 1)..] : line;
    }

    // Type: sabse surakshit raasta value-set (pattern) hai — focus nahi chahiye,
    // parallel agent me akshar nahi bigadte. Ref na diya ho aur window me ek hi
    // editor ho to wahi chuno. Keyboard sirf aakhri raasta: ek samay ek agent
    // (InputGate), HAR akshar se pehle window ki jaanch, aur baad me padh kar
    // milaan — "type ho gaya" tabhi jab sach me dikha.
    private JsonObject Type(JsonObject args)
    {
        var text = args["text"]?.GetValue<string>()
            ?? throw new CommandError("bad_args", "type ke liye text chahiye");
        var append = args["append"]?.GetValue<bool>() ?? false;
        var agent = Agents.Current;
        var (snap, background) = CaptureTarget(args);
        EnsureUsable(snap);
        AutomationElement? el = null;
        if (args["ref"]?.GetValue<string>() is string mapRef && ScreenMap.IsMapRef(mapRef))
        {
            var item = ScreenMap.Verify(mapRef, snap.Handle);
            var b = item.Bounds;
            if (background) { GainForeground(snap, $"{mapRef} me type", args); background = false; }
            Glide(b.Left + b.Width / 2, b.Top + b.Height / 2);
            lock (InputGate.Lock)
            {
                if (Native.GetForegroundWindow() != snap.Handle)
                    throw new CommandError("WRONG_WINDOW", "type se pehle window badal gayi — kuch nahi likha");
                var (posted, _) = BackgroundInput.Click(snap.Handle, b.Left + b.Width / 2, b.Top + b.Height / 2, false);
                if (!posted) { GuardOwnerBusy(args, "type ke liye click"); Input.Click(b.Left + b.Width / 2, b.Top + b.Height / 2); }
            }
            Thread.Sleep(120);
        }
        else if (args["ref"]?.GetValue<string>() is string refName) el = _screen.ResolveRef(refName, snap.Handle);
        else if (!(args["keyboard"]?.GetValue<bool>() ?? false))
            el = _screen.SingleEditor(snap); // ref nahi, par ek hi editor: value-set
        if (el != null)
        {
            var isPassword = false;
            try { isPassword = el.Properties.IsPassword.ValueOrDefault; } catch { }
            if (isPassword)
                throw new CommandError("GUARD_BLOCKED",
                    "password field me main type nahi karunga — password PC wala khud bharega");
            // Value pattern pehle, bina focus chhine. Yahi background chaal hai.
            try
            {
                var value = el.Patterns.Value.PatternOrDefault;
                if (value != null && !value.IsReadOnly.ValueOrDefault)
                {
                    var current = append ? value.Value.ValueOrDefault ?? "" : "";
                    var fgBefore = Native.GetForegroundWindow();
                    CheckPaused(agent);
                    value.SetValue(current + text);
                    if (background && Native.GetForegroundWindow() != fgBefore)
                        FocusGuard.Restore(fgBefore);
                    if (!background) MarkType(el);
                    var after = ScreenReader.ReadValue(el);
                    var okv = after != null && after.Contains(text, StringComparison.Ordinal);
                    var res = AfterAction(okv ? "type ho gaya (value set, padh kar pakka)" :
                        "type bheja (value set) — PAR padh kar mel NAHI khaya, screen dekho", snap.Handle);
                    res["verified"] = after == null ? null : okv;
                    res["method"] = "value";
                    return res;
                }
            }
            catch (CommandError) { throw; }
            catch { }
            if (background) { GainForeground(snap, "is field me type", args); background = false; }
            try { el.Focus(); } catch { }
            Thread.Sleep(120);
            if (!append)
            {
                lock (InputGate.Lock)
                {
                    if (Native.GetForegroundWindow() != snap.Handle)
                        throw new CommandError("WRONG_WINDOW", "type se pehle window badal gayi — kuch nahi likha");
                    Input.PressCombo("ctrl+a");
                }
                Thread.Sleep(60);
            }
            MarkType(el);
        }
        else
        {
            if (background) { GainForeground(snap, "type (ref ke bina keyboard hi raasta hai)", args); background = false; }
            MarkType(null);
        }
        var typed = KeyboardType(snap.Handle, text, agent, args);
        // Baad me padh kar milaan (jahan app padhne de).
        var seen = el != null ? ScreenReader.ReadValue(el) : _screen.FocusedText(snap.Handle);
        bool? verified = seen == null ? null : seen.Contains(text, StringComparison.Ordinal);
        var note = verified switch
        {
            true => "type ho gaya (keyboard, har akshar par window jaanchi, padh kar pakka)",
            false => "type bheja (keyboard) — PAR padh kar mel NAHI khaya; dobara mat bhejo, pehle screen dekho",
            _ => "type bheja (keyboard, har akshar par window jaanchi); app ne padhne nahi diya — screen se pakka karo",
        };
        var result = AfterAction(note, snap.Handle);
        result["typed_chars"] = typed;
        result["verified"] = verified;
        result["method"] = "keyboard";
        if (verified == false && seen != null) result["seen_tail"] = seen.Length > 80 ? seen[^80..] : seen;
        return result;
    }

    // Keyboard: ek samay ek agent. Har akshar se pehle: Pause? wahi window saamne?
    // Galat window me ek bhi akshar nahi.
    private int KeyboardType(IntPtr target, string text, string agent, JsonObject args)
    {
        GuardOwnerBusy(args, "keyboard type");
        var typed = 0;
        lock (InputGate.Lock)
        {
            foreach (var rune in text.EnumerateRunes())
            {
                try { CheckPaused(agent); }
                catch (CommandError e)
                {
                    throw new CommandError(e.Code, $"{e.Message} — {typed}/{text.Length} akshar hi gaye, baaki roke");
                }
                if (Native.GetForegroundWindow() != target)
                    throw new CommandError("WRONG_WINDOW",
                        $"type ke beech window badal gayi (abhi saamne \"{Native.WindowTitle(Native.GetForegroundWindow())}\") — {typed}/{text.Length} akshar hi gaye, baaki roke");
                Input.TypeText(rune.ToString());
                typed += rune.Utf16SequenceLength;
            }
        }
        return typed;
    }

    // Type ka nishaan: caret mile to wahan, warna element ke beech me,
    // warna cursor par.
    private void MarkType(AutomationElement? el)
    {
        if (Native.TryGetCaretPoint(out var caret))
        {
            _onMarker(caret.X, caret.Y, true);
            return;
        }
        if (el != null)
        {
            try
            {
                var rect = el.BoundingRectangle;
                _onMarker((int)(rect.Left + rect.Width / 2),
                    (int)(rect.Top + rect.Height / 2), true);
                return;
            }
            catch { }
        }
        var cursor = Native.CursorPoint();
        _onMarker(cursor.X, cursor.Y, true);
    }

    private JsonObject Key(JsonObject args)
    {
        var keys = args["keys"]?.GetValue<string>() ?? args["key"]?.GetValue<string>()
            ?? throw new CommandError("bad_args", "key ke liye keys chahiye, jaise \"ctrl+s\"");
        if (Native.IsLocked())
            throw new CommandError("LOCKED", "PC lock hai");
        // Key hamesha saamne wali window ko jati hai; background window
        // naam di ho aur ijazat na ho to saaf mana karo.
        var (snap, background) = CaptureTarget(args);
        EnsureUsable(snap);
        if (background) GainForeground(snap, $"key \"{keys}\"", args);
        GuardOwnerBusy(args, $"key \"{keys}\"");
        lock (InputGate.Lock)
        {
            CheckPaused(Agents.Current);
            if (Native.GetForegroundWindow() != snap.Handle)
                throw new CommandError("WRONG_WINDOW", "key se pehle window badal gayi — key nahi dabayi");
            Input.PressCombo(keys);
        }
        return AfterAction($"key dab gayi: {keys}", snap.Handle);
    }

    private JsonObject Scroll(JsonObject args)
    {
        var direction = args["direction"]?.GetValue<string>() ?? "down";
        var (snap, background) = CaptureTarget(args);
        EnsureUsable(snap);
        if (background) { GainForeground(snap, "scroll", args); background = false; }
        int x, y;
        if (args["ref"]?.GetValue<string>() is string refName)
        {
            var rect = _screen.ResolveRef(refName, snap.Handle).BoundingRectangle;
            x = (int)(rect.Left + rect.Width / 2);
            y = (int)(rect.Top + rect.Height / 2);
        }
        else if (Native.GetWindowRectPublic(snap.Handle, out var wr))
        {
            x = wr.Left + wr.Width / 2;
            y = wr.Top + wr.Height / 2;
        }
        else
        {
            var bounds = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
            x = bounds.Width / 2;
            y = bounds.Height / 2;
        }
        var delta = direction.ToLowerInvariant() switch
        {
            "up" => 600, "down" => -600, _ => -600,
        };
        GuardOwnerBusy(args, "scroll");
        lock (InputGate.Lock)
        {
            CheckPaused(Agents.Current);
            if (Native.GetForegroundWindow() != snap.Handle)
                throw new CommandError("WRONG_WINDOW", "scroll se pehle window badal gayi — scroll nahi kiya");
            _onMarker(x, y, false);
            Input.Wheel(x, y, delta);
        }
        return AfterAction($"scroll {direction} ho gaya", snap.Handle);
    }

    // Tasveer: window (background bhi) ya poora desktop (saare monitor).
    // Naya helper (`_pieces`) ho to poori tasveer ek jawab me — gine hue tukde
    // BigStore sambhalta hai. Tasveer chhoti karke "jugaad" nahi.
    private JsonObject Screenshot(JsonObject args)
    {
        var desktop = args["desktop"]?.GetValue<bool>() ?? false;
        Bitmap bitmap;
        Rectangle bounds;
        var background = false;
        var title = "Desktop";
        if (desktop)
        {
            if (Native.IsLocked()) throw new CommandError("LOCKED", "PC lock hai");
            bounds = SystemInformation.VirtualScreen;
            bitmap = new Bitmap(bounds.Width, bounds.Height);
            using var g = Graphics.FromImage(bitmap);
            g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
            // Suraksha: guarded (banking/password) window ke hisse kaale.
            foreach (var gw in Native.VisibleWindows().Where(x => Guard.IsBlocked(x.Process, x.Title) || Guard.IsUac(x.Process)))
                if (Native.GetWindowRectPublic(gw.Handle, out var r))
                    g.FillRectangle(Brushes.Black, r.Left - bounds.Left, r.Top - bounds.Top, r.Width, r.Height);
        }
        else
        {
            var (snap, bg) = CaptureTarget(args); // guard/UAC jaanch yahi se
            EnsureUsable(snap);
            background = bg;
            title = snap.Title;
            if (background)
            {
                if (Native.IsIconic(snap.Handle))
                    throw new CommandError("window_minimized",
                        "window minimized hai — background tasveer nahi banegi, pehle focus_window se saamne lao");
                bitmap = Native.PrintWindowBitmap(snap.Handle)
                    ?? throw new CommandError("screenshot_failed",
                        "background window ki tasveer nahi bani (kuch app dete nahi) — window saamne laakar screenshot lo");
                bounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            }
            else
            {
                // v0.6.6: --window / --process = only that window, never the
                // whole screen. No target = the primary screen, as before.
                var named = args["window"] != null || args["process"] != null;
                if (named && Native.GetWindowRectPublic(snap.Handle, out var wr0))
                    bounds = Rectangle.Intersect(wr0, SystemInformation.VirtualScreen);
                else
                    bounds = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
                if (bounds.Width <= 0 || bounds.Height <= 0)
                    throw new CommandError("screenshot_failed", "window is off-screen -- nothing to capture");
                bitmap = new Bitmap(bounds.Width, bounds.Height);
                using var g = Graphics.FromImage(bitmap);
                g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
                if (named) bounds = new Rectangle(0, 0, bounds.Width, bounds.Height);
            }
        }
        using var owned = bitmap;
        var bigOk = args["_big_ok"]?.GetValue<bool>() ?? false;
        var maxW = Math.Clamp(args["max_width"]?.GetValue<int>() ?? (desktop ? 1600 : 800), 320, 3840);
        var scale = Math.Min(1.0, (double)maxW / bounds.Width);
        var w = Math.Max(1, (int)(bounds.Width * scale));
        var h = Math.Max(1, (int)(bounds.Height * scale));
        using var small = new Bitmap(bitmap, w, h);
        using var ms = new MemoryStream();
        var encoder = ImageCodecInfo.GetImageEncoders()
            .First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var encoderParams = new EncoderParameters(1);
        encoderParams.Param[0] = new EncoderParameter(
            System.Drawing.Imaging.Encoder.Quality, (long)Math.Clamp(args["quality"]?.GetValue<int>() ?? 70, 30, 95));
        small.Save(ms, encoder, encoderParams);
        var bytes = ms.ToArray();
        var res = new JsonObject
        {
            ["format"] = "jpeg",
            ["bytes"] = bytes.Length,
            ["sha256"] = BigStore.Hex(System.Security.Cryptography.SHA256.HashData(bytes)),
            ["width"] = w,
            ["height"] = h,
            ["screen_width"] = bounds.Width,
            ["screen_height"] = bounds.Height,
            ["origin_x"] = desktop ? bounds.Left : 0,
            ["origin_y"] = desktop ? bounds.Top : 0,
            ["window"] = title,
            ["desktop"] = desktop,
            ["background"] = background,
        };
        if (bigOk)
        {
            res["chunks"] = 1;
            res["base64"] = Convert.ToBase64String(bytes); // poori; transport tukde karta hai
            return res;
        }
        // Purana helper: tasveer PC par, pehla tukda jawab me, baaki screenshot_chunk se.
        var shotId = ShotStore.Put(bytes);
        res["shot_id"] = shotId;
        res["chunks"] = ShotStore.Chunks(bytes.Length);
        res["base64"] = ShotStore.Chunk(shotId, 0)["base64"]!.GetValue<string>();
        return res;
    }

    private JsonObject OpenApp(JsonObject args)
    {
        var name = args["name"]?.GetValue<string>() ?? args["path"]?.GetValue<string>()
            ?? throw new CommandError("bad_args", "open_app ke liye name chahiye");
        if (Native.IsLocked())
            throw new CommandError("LOCKED", "PC lock hai");
        var background = args["background"]?.GetValue<bool>() ?? false;
        Activity.SetTargetText(Activity.KindOf(Path.GetFileNameWithoutExtension(name)), "khol raha: " + name);
        if (background)
        {
            // Seedha CreateProcess (SW_SHOWNOACTIVATE) — Explorer ke raaste nahi,
            // jo file kholne par app ko focus chheenne ki chhoot deta tha.
            // Phir bhi koi app saamne aaye to turant malik ki window wapas,
            // aur jawab me imaandaari se: chheena tha ya nahi, kitni der.
            var r = QuietLaunch.Launch(name);
            var note = r.Stolen
                ? (r.Restored ? $"{name} khula; usne {r.StolenMs} ms ke liye focus chheena tha — turant wapas kiya, aapki window saamne hai"
                              : $"{name} khula par usne focus chheen liya aur wapas nahi aaya — background=false")
                : $"{name} background me khula, aapka focus ek pal bhi nahi hila";
            var res = AfterAction(note);
            res["background"] = r.StayedBack;
            res["focus_stolen"] = r.Stolen;
            res["focus_stolen_ms"] = r.StolenMs;
            res["focus_restored"] = r.Restored;
            res["launch"] = r.Method;
            if (r.NewWindow != IntPtr.Zero) res["new_window"] = Native.WindowTitle(r.NewWindow);
            return res;
        }
        try
        {
            Process.Start(new ProcessStartInfo(name) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            throw new CommandError("open_failed", $"\"{name}\" nahi khula: {e.Message}");
        }
        Thread.Sleep(1200);
        return AfterAction($"app kholne ko kaha: {name}");
    }

    private JsonObject ListFiles(JsonObject args)
    {
        var path = args["path"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(path))
        {
            return new JsonObject
            {
                ["allowed_folders"] = new JsonArray(
                    _cfg.AllowedFolders.Select(f => (JsonNode)f).ToArray()),
                ["note"] = "path do; sirf chune hue folder ke andar ki suchi milegi",
            };
        }
        var full = Path.GetFullPath(path);
        var allowed = _cfg.AllowedFolders.Any(root =>
            full.Equals(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase) ||
            full.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase));
        if (!allowed)
            throw new CommandError("GUARD_BLOCKED",
                "ye folder chuni hui suchi me nahi hai — tray se folder jodo ya chune hue folder ka path do");
        if (!Directory.Exists(full))
            throw new CommandError("not_found", $"folder nahi mila: {full}");
        var entries = new JsonArray();
        foreach (var entry in Directory.EnumerateFileSystemEntries(full).Take(500))
        {
            var info = new FileInfo(entry);
            var isDir = Directory.Exists(entry);
            entries.Add(new JsonObject
            {
                ["name"] = Path.GetFileName(entry),
                ["dir"] = isDir,
                ["size"] = isDir ? null : info.Length,
                ["modified"] = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
            });
        }
        return new JsonObject { ["path"] = full, ["entries"] = entries };
    }

    // Kachcha PowerShell/cmd: tray toggle default BAND. Har command ka
    // record log file + tray me. Ijazat matlab poora control — isliye
    // asli rok toggle, Pause aur record hai.
    private JsonObject Shell(JsonObject args)
    {
        if (!_cfg.AllowShell)
            throw new CommandError("SHELL_DISABLED",
                "PowerShell/cmd band hai — PC wale ko tray me \"PowerShell ijazat\" chalu karna hoga");
        var command = args["command"]?.GetValue<string>()
            ?? throw new CommandError("bad_args", "shell ke liye command chahiye");
        var shell = (args["shell"]?.GetValue<string>() ?? "powershell").ToLowerInvariant();
        var timeoutMs = Math.Clamp(args["timeout_ms"]?.GetValue<int>() ?? 30000, 1000, 110000);
        Log.Write($"shell ({shell}): {command}");
        Activity.SetTargetText("shell", shell == "cmd" ? "Command Prompt (chhupa, bina window)" : "PowerShell (chhupa, bina window)");
        _onActivity("shell: " + (command.Length > 60 ? command[..60] + "…" : command));

        var psi = shell == "cmd"
            ? new ProcessStartInfo("cmd.exe", "/c " + command)
            : new ProcessStartInfo("powershell.exe",
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command " +
                "\"" + command.Replace("\"", "\\\"") + "\"");
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;

        using var proc = Process.Start(psi)
            ?? throw new CommandError("shell_failed", "shell nahi chala");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(timeoutMs))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new CommandError("shell_timeout",
                $"command {timeoutMs / 1000} second me khatm nahi hua, band kar diya");
        }
        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        const int cap = 32768;
        return new JsonObject
        {
            ["exit_code"] = proc.ExitCode,
            ["stdout"] = stdout.Length > cap ? stdout[..cap] + "\n…[kata hua]" : stdout,
            ["stderr"] = stderr.Length > cap ? stderr[..cap] + "\n…[kata hua]" : stderr,
        };
    }

    private JsonObject WaitFor(JsonObject args)
    {
        var timeoutMs = Math.Clamp(args["timeout_ms"]?.GetValue<int>() ?? 8000, 500, 110000);
        var text = args["text"]?.GetValue<string>();
        var gone = args["text_gone"]?.GetValue<string>();
        var window = args["window"]?.GetValue<string>();
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            var snap = _screen.Capture();
            var matched =
                (text == null || snap.Lines.Any(l =>
                    l.Contains(text, StringComparison.OrdinalIgnoreCase))) &&
                (gone == null || !snap.Lines.Any(l =>
                    l.Contains(gone, StringComparison.OrdinalIgnoreCase))) &&
                (window == null || snap.Title.Contains(window, StringComparison.OrdinalIgnoreCase));
            if (matched)
            {
                var json = _screen.ScreenJson(snap);
                json["matched"] = true;
                return json;
            }
            if (DateTime.UtcNow >= deadline)
            {
                var json = _screen.ScreenJson(snap);
                json["matched"] = false;
                return json;
            }
            Thread.Sleep(400);
        }
    }

    // Code Mode chaal: poora workflow ek packet me, kadam PC par hi
    // chalte hain, sirf nateeja wapas jata hai. Shart: if_text /
    // if_not_text (screen par ho/na ho tabhi kadam chale).
    private JsonObject Batch(JsonObject args)
    {
        var steps = args["steps"] as JsonArray
            ?? throw new CommandError("bad_args", "batch ke liye steps suchi chahiye");
        if (steps.Count == 0 || steps.Count > 50)
            throw new CommandError("bad_args", "batch me 1..50 kadam rakho");
        var results = new JsonArray();
        var ok = true;
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not JsonObject step) continue;
            var stepCmd = step["cmd"]?.GetValue<string>() ?? "";
            var stepArgs = step["args"] as JsonObject ?? new JsonObject();
            var onError = step["on_error"]?.GetValue<string>() ?? "stop";
            try
            {
                var ifText = step["if_text"]?.GetValue<string>();
                var ifNotText = step["if_not_text"]?.GetValue<string>();
                if (ifText != null || ifNotText != null)
                {
                    var snap = _screen.Capture();
                    var has = (string t) => snap.Lines.Any(l =>
                        l.Contains(t, StringComparison.OrdinalIgnoreCase));
                    if ((ifText != null && !has(ifText)) || (ifNotText != null && has(ifNotText)))
                    {
                        results.Add(new JsonObject
                        {
                            ["step"] = i, ["cmd"] = stepCmd, ["skipped"] = true,
                            ["note"] = "shart poori nahi hui",
                        });
                        continue;
                    }
                }
                if (stepArgs["_agent"] == null) stepArgs["_agent"] = Agents.Current;
                var result = Execute(stepCmd, stepArgs);
                // Har kadam ka POORA nateeja (padhne wale kadam ka asal data bhi).
                // Bada ho to transport gine hue tukdon me laata hai.
                var summary = new JsonObject { ["step"] = i, ["cmd"] = stepCmd, ["ok"] = true };
                if (result is JsonObject obj)
                {
                    foreach (var k in new[] { "note", "matched", "exit_code", "verified" })
                        if (obj[k] != null) summary[k] = obj[k]!.DeepClone();
                }
                summary["result"] = result.DeepClone();
                results.Add(summary);
                if (stepCmd == "wait_for" && summary["matched"]?.GetValue<bool>() == false
                    && onError == "stop")
                {
                    ok = false;
                    break;
                }
            }
            catch (CommandError e)
            {
                var fail = new JsonObject
                {
                    ["step"] = i, ["cmd"] = stepCmd, ["ok"] = false,
                    ["code"] = e.Code, ["error"] = e.Message,
                };
                if (e.Data2 != null) fail["data"] = e.Data2.DeepClone();
                results.Add(fail);
                if (onError == "stop") { ok = false; break; }
            }
        }
        return new JsonObject { ["ok"] = ok, ["results"] = results };
    }

    private JsonObject Windows()
    {
        var arr = new JsonArray();
        var locks = WindowLocks.Snapshot().ToDictionary(l => l.Handle);
        foreach (var w in Native.VisibleWindows().Take(60))
        {
            var o = new JsonObject
            {
                ["title"] = w.Title,
                ["process"] = w.Process,
                ["handle"] = (long)w.Handle,
                ["guarded"] = Guard.IsBlocked(w.Process, w.Title),
            };
            if (locks.TryGetValue((long)w.Handle, out var l))
            {
                o["locked_by"] = l.Agent;
                o["lock_seconds_left"] = l.SecondsLeft;
            }
            arr.Add(o);
        }
        return new JsonObject { ["windows"] = arr, ["alerts"] = WindowWatch.Check() };
    }

    // Focus: "saamne aa gayi" sirf JAANCH ke baad. Pehle bina jaanch ke ye note
    // aata tha jabki asal saamne dusri window thi.
    private JsonObject FocusWindow(JsonObject args)
    {
        var match = FindWindow(args["title"]?.GetValue<string>() ?? args["window"]?.GetValue<string>(),
            args["process"]?.GetValue<string>());
        if (Guard.IsBlocked(match.Process, match.Title))
            throw new CommandError("GUARD_BLOCKED", $"\"{match.Title}\" par haath band hai");
        GuardOwn(match.Handle);
        ClaimWindow(match.Handle, match.Title);
        CheckPaused(Agents.Current);
        if (Native.GetForegroundWindow() != match.Handle)
            GuardOwnerBusy(args, $"\"{match.Title}\" saamne laana");
        if (!FocusGuard.Bring(match.Handle))
        {
            var fg = Native.GetForegroundWindow();
            throw new CommandError("FOCUS_FAILED",
                $"\"{match.Title}\" saamne nahi aayi — abhi saamne \"{Native.WindowTitle(fg)}\" hai (Windows ne roka ya malik ne dusri khidki li)",
                new JsonObject { ["foreground"] = Native.WindowTitle(fg) });
        }
        var res = AfterAction($"window saamne aayi (jaanch ke baad pakka): {match.Title}", match.Handle);
        res["verified"] = Native.GetForegroundWindow() == match.Handle;
        return res;
    }

    // Window chunna lock/unlock ke liye: handle (windows suchi se), ya
    // window/process naam, ya kuch na do to saamne wali.
    private Native.WindowInfo ResolveWindowArg(JsonObject args)
    {
        Native.WindowInfo w;
        var handle = args["handle"]?.GetValue<long>() ?? args["hwnd"]?.GetValue<long>();
        if (handle is long h)
            w = Native.VisibleWindows().FirstOrDefault(x => (long)x.Handle == h)
                ?? throw new CommandError("not_found", $"handle {h} wali window ab nahi hai — windows suchi dobara dekho");
        else if (args["window"] != null || args["process"] != null || args["title"] != null)
            w = FindWindow(args["window"]?.GetValue<string>() ?? args["title"]?.GetValue<string>(),
                args["process"]?.GetValue<string>());
        else
        {
            var fg = Native.GetForegroundWindow();
            w = Native.VisibleWindows().FirstOrDefault(x => x.Handle == fg)
                ?? throw new CommandError("no_window", "saamne koi window nahi hai — window/process/handle do");
        }
        if (Guard.IsBlocked(w.Process, w.Title) || Guard.IsUac(w.Process))
            throw new CommandError("GUARD_BLOCKED", $"\"{w.Title}\" par haath band hai");
        GuardOwn(w.Handle);
        return w;
    }

    // LOCK: kaam shuru se pehle apni window baant lo. Dusre ka lock ho to
    // LOCKED_BY_OTHER. Apna lock dobara lock karne se taaza (renew) hota hai.
    private JsonObject LockCmd(JsonObject args, string agent)
    {
        var w = ResolveWindowArg(args);
        var minutes = args["minutes"]?.GetValue<int>() ?? WindowLocks.DefaultMinutes;
        var r = WindowLocks.Acquire((long)w.Handle, agent, w.Title, minutes);
        Agents.SetTarget(agent, (long)w.Handle, w.Title);
        Log.Write($"lock: \"{agent}\" ne \"{w.Title}\" lock kiya ({r.SecondsLeft}s)");
        return new JsonObject
        {
            ["ok"] = true,
            ["locked"] = true,
            ["renewed"] = r.Renewed,
            ["window"] = w.Title,
            ["process"] = w.Process,
            ["handle"] = (long)w.Handle,
            ["holder"] = agent,
            ["seconds_left"] = r.SecondsLeft,
            ["note"] = $"\"{w.Title}\" ab \"{agent}\" ki hai — dusra agent is par likhega to LOCKED_BY_OTHER milega; " +
                       "padhna sab kar sakte hain, malik ka haath isse bandha nahi",
        };
    }

    private JsonObject UnlockCmd(JsonObject args, string agent)
    {
        if (args["all"]?.GetValue<bool>() == true)
        {
            WindowLocks.ReleaseAll(agent);
            return new JsonObject { ["ok"] = true, ["unlocked"] = "all", ["holder"] = agent,
                ["note"] = $"\"{agent}\" ke saare lock khul gaye" };
        }
        var w = ResolveWindowArg(args);
        var was = WindowLocks.Release((long)w.Handle, agent, w.Title);
        return new JsonObject
        {
            ["ok"] = true,
            ["unlocked"] = was,
            ["window"] = w.Title,
            ["handle"] = (long)w.Handle,
            ["note"] = was ? $"\"{w.Title}\" ka lock khul gaya" : $"\"{w.Title}\" par lock tha hi nahi",
        };
    }

    // Virtual click: SIRF PostMessage raasta — asli cursor/focus kabhi nahi
    // chhinta, aur na chale to saaf error (foreground fallback nahi).
    // verified: screen badla to true; na badla to null (asar dikha nahi —
    // click laga ya nahi, pakka nahi; dobara andha click mat karo).
    private JsonObject VirtualClick(JsonObject args)
    {
        var (snap, background) = CaptureTarget(args);
        EnsureUsable(snap);
        int x, y;
        string what;
        if (args["ref"]?.GetValue<string>() is string mapRef && ScreenMap.IsMapRef(mapRef))
        {
            var item = ScreenMap.Verify(mapRef, snap.Handle);
            x = item.Bounds.Left + item.Bounds.Width / 2;
            y = item.Bounds.Top + item.Bounds.Height / 2;
            what = $"{mapRef} (\"{item.Text}\")";
        }
        else if (args["ref"]?.GetValue<string>() is string refName)
        {
            var el = _screen.ResolveRef(refName, snap.Handle);
            var rect = el.BoundingRectangle;
            x = (int)(rect.Left + rect.Width / 2);
            y = (int)(rect.Top + rect.Height / 2);
            what = $"\"{SafeName(el)}\"";
        }
        else if (args["text"]?.GetValue<string>() is string text)
        {
            var el = _screen.FindByText(snap, text)
                ?? throw new CommandError("not_found", $"\"{text}\" screen par nahi mila");
            var rect = el.BoundingRectangle;
            x = (int)(rect.Left + rect.Width / 2);
            y = (int)(rect.Top + rect.Height / 2);
            what = $"\"{text}\"";
        }
        else if (args["x"] != null && args["y"] != null)
        {
            x = args["x"]!.GetValue<int>();
            y = args["y"]!.GetValue<int>();
            if (Native.GetWindowRectPublic(snap.Handle, out var wr) && !wr.Contains(x, y))
                throw new CommandError("OUT_OF_WINDOW", $"({x},{y}) \"{snap.Title}\" ke bahar hai — click nahi kiya");
            what = $"({x},{y})";
        }
        else throw new CommandError("bad_args", "vclick ke liye ref, text ya x/y chahiye");

        Glide(x, y);
        var right = args["right"]?.GetValue<bool>() ?? false;
        // v0.6.6: Chromium/Electron -> background-only click engine (UIA,
        // then posted to the Chromium child), checked, never foreground.
        if (ChromiumA11y.IsChromiumTree(snap.Handle))
        {
            var bgOnly = (JsonObject)args.DeepClone();
            bgOnly["allow_foreground"] = false;
            return VerifiedClick(snap, background, x, y, right, what, bgOnly, null, new Rectangle(x - 12, y - 12, 24, 24));
        }
        var fgBefore = Native.GetForegroundWindow();
        var (ok, why, childClass) = BackgroundInput.ClickEx(snap.Handle, x, y, right);
        if (!ok)
            throw new CommandError("VIRTUAL_CLICK_FAILED",
                $"virtual click nahi chala: {why} — kuch nahi chhua. " +
                "Is window ke liye tap (pattern) ya ijazat ke saath foreground raasta lo",
                new JsonObject { ["child_class"] = childClass, ["window"] = snap.Title });
        _onMarker(x, y, false);
        var res = AfterAction($"virtual click bheja: {what} (PostMessage, cursor/focus nahi hila)", snap.Handle);
        var changed = ScreenChanged(snap.Lines, res);
        res["method"] = "postmessage";
        res["posted"] = true;
        res["child_class"] = childClass;
        res["background"] = background;
        res["focus_kept"] = Native.GetForegroundWindow() == fgBefore;
        res["verified"] = changed ? true : null;
        if (!changed)
            res["note"] = $"virtual click bheja: {what} — PAR screen par badlaav nahi dikha; " +
                          "asar hua ya nahi pakka nahi, pehle screen dekho, andha dobara click mat karo";
        return res;
    }

    // Virtual type: editor child par WM_CHAR. Value-set (type) se alag ye
    // akshar-akshar bhejta hai (append jaisa vyavhaar, caret jahan ho).
    // verified padh kar: text dikha to true, nahi dikha to false/null imaandaar.
    private JsonObject VirtualType(JsonObject args)
    {
        var text = args["text"]?.GetValue<string>()
            ?? throw new CommandError("bad_args", "vtype ke liye text chahiye");
        var (snap, background) = CaptureTarget(args);
        EnsureUsable(snap);
        AutomationElement? el = null;
        if (args["ref"]?.GetValue<string>() is string refName && !ScreenMap.IsMapRef(refName))
        {
            el = _screen.ResolveRef(refName, snap.Handle);
            var isPassword = false;
            try { isPassword = el.Properties.IsPassword.ValueOrDefault; } catch { }
            if (isPassword)
                throw new CommandError("GUARD_BLOCKED",
                    "password field me main type nahi karunga — password PC wala khud bharega");
        }
        else el = _screen.SingleEditor(snap);
        var fgBefore = Native.GetForegroundWindow();
        var (ok, why, childClass, posted) = BackgroundInput.TypeText(snap.Handle, text);
        if (!ok && posted == 0)
            throw new CommandError("VIRTUAL_TYPE_FAILED",
                $"virtual type nahi chala: {why} — kuch nahi likha. " +
                "Is window ke liye type (value-set) ya ijazat ke saath keyboard raasta lo",
                new JsonObject { ["child_class"] = childClass, ["window"] = snap.Title });
        Thread.Sleep(250);
        var seen = el != null ? ScreenReader.ReadValue(el) : _screen.FocusedText(snap.Handle);
        bool? verified = seen == null ? null : seen.Contains(text, StringComparison.Ordinal);
        var note = verified switch
        {
            true => "virtual type ho gaya (WM_CHAR, padh kar pakka; cursor/focus nahi hila)",
            false => "virtual type bheja (WM_CHAR) — PAR padh kar mel NAHI khaya; dobara mat bhejo, pehle screen dekho",
            _ => "virtual type bheja (WM_CHAR); app ne padhne nahi diya — screen se pakka karo",
        };
        if (!ok) note += $" — {why}";
        var res = AfterAction(note, snap.Handle);
        res["method"] = "postmessage";
        res["posted_chars"] = posted;
        res["child_class"] = childClass;
        res["background"] = background;
        res["focus_kept"] = Native.GetForegroundWindow() == fgBefore;
        res["verified"] = verified;
        if (verified == false && seen != null) res["seen_tail"] = seen.Length > 80 ? seen[^80..] : seen;
        return res;
    }

    private static bool ScreenChanged(List<string> before, JsonObject after)
    {
        if (after["lines"] is not JsonArray lines) return false;
        static string Strip(string l) { var i = l.IndexOf(' '); return i > 0 ? l[(i + 1)..] : l; }
        var b = before.Select(Strip).ToHashSet();
        var a = lines.Select(l => Strip(l?.GetValue<string>() ?? "")).ToHashSet();
        return !b.SetEquals(a);
    }

    // Khidkiyaan sajana: barabar aakaar, tay jagah, koi kisi ko na dhake. Malik
    // ki khidki (keep, ya abhi saamne wali agar suchi me nahi) apni jagah rehti
    // hai aur baaki uske bahar ki sabse badi jagah me. Focus nahi chheenta.
    private JsonObject Tile(JsonObject args)
    {
        var specs = args["windows"] as JsonArray
            ?? throw new CommandError("bad_args", "tile ke liye windows: [\"Notepad\", {\"process\":\"chrome\"}] chahiye");
        var targets = new List<Native.WindowInfo>();
        foreach (var sp in specs)
        {
            Native.WindowInfo w = sp is JsonObject o
                ? FindWindow(o["window"]?.GetValue<string>() ?? o["title"]?.GetValue<string>(), o["process"]?.GetValue<string>())
                : FindWindow(sp!.GetValue<string>(), null);
            if (Guard.IsBlocked(w.Process, w.Title)) throw new CommandError("GUARD_BLOCKED", $"\"{w.Title}\" par haath band hai");
            GuardOwn(w.Handle);
            if (targets.All(t => t.Handle != w.Handle)) targets.Add(w);
        }
        if (targets.Count == 0 || targets.Count > 12) throw new CommandError("bad_args", "1..12 khidkiyaan do");
        foreach (var t in targets) ClaimWindow(t.Handle, t.Title);
        var fgBefore = Native.GetForegroundWindow();
        IntPtr keep = IntPtr.Zero;
        if (args["keep"]?.GetValue<string>() is string keepTitle)
            keep = FindWindow(keepTitle, null).Handle;
        else if (targets.All(t => t.Handle != fgBefore) && !IsOwnWindow(fgBefore))
            keep = fgBefore; // malik ki chat/khidki: chhedo mat
        Rectangle? keepRect = keep != IntPtr.Zero && Native.GetWindowRectPublic(keep, out var kr) ? kr : null;
        var screen = System.Windows.Forms.Screen.FromHandle(keep != IntPtr.Zero ? keep : targets[0].Handle);
        var rects = TileLayout.Compute(screen.WorkingArea, targets.Count, keepRect,
            args["mode"]?.GetValue<string>() ?? "grid");
        var placed = new JsonArray();
        for (var i = 0; i < targets.Count; i++)
        {
            CheckPaused(Agents.Current);
            WindowPlacer.Place(targets[i].Handle, rects[i]);
        }
        Thread.Sleep(250);
        for (var i = 0; i < targets.Count; i++)
        {
            Native.GetWindowRectPublic(targets[i].Handle, out var now);
            placed.Add(new JsonObject
            {
                ["window"] = targets[i].Title,
                ["want"] = $"{rects[i].X},{rects[i].Y} {rects[i].Width}x{rects[i].Height}",
                ["got"] = $"{now.X},{now.Y} {now.Width}x{now.Height}",
                ["ok"] = Math.Abs(now.X - rects[i].X) <= 16 && Math.Abs(now.Width - rects[i].Width) <= 32,
            });
        }
        var keepAfter = keep != IntPtr.Zero && Native.GetWindowRectPublic(keep, out var ka) ? ka : (Rectangle?)null;
        return new JsonObject
        {
            ["tiled"] = placed,
            ["kept"] = keep != IntPtr.Zero ? Native.WindowTitle(keep) : null,
            ["kept_unmoved"] = keepRect == null || keepAfter == keepRect,
            ["focus_unchanged"] = Native.GetForegroundWindow() == fgBefore,
            ["note"] = "khidkiyaan sajai — focus nahi chheena",
        };
    }

    private static string SafeName(AutomationElement el)
    {
        try { return el.Name ?? el.ControlType.ToString(); }
        catch { return "element"; }
    }
}
