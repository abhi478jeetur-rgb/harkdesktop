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
public sealed class CommandHandler
{
    private readonly Config _cfg;
    private readonly ScreenReader _screen = new();
    private readonly Func<bool> _isPaused;
    private readonly Action<string> _onActivity; // tray icon rang + record
    private readonly Action<string> _onStart;    // glow + floating button on
    private readonly Action<string> _onEnd;      // glow band (1.5s baad)
    private readonly Action<int, int, bool> _onMarker; // click/type nishaan (x, y, typing)
    public Action<Point, int>? OnGlide;                  // agent cursor ko wahan chalao (rukta hai)
    public Action<string, bool>? OnNotify;               // tray khabar (text, galti?)
    private static readonly HashSet<string> WriteCmds = new()
    {
        "tap", "click", "type", "key", "scroll", "open_app", "shell", "batch", "workflow",
        "focus_window", "file_put", "file_get",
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
    // gunaank par toot). Isliye naya helper `_pieces` bheje to har bada jawab
    // gzip karke PC par rakho, aur sirf chhota lifafa bhejo; helper chhote
    // tukde (`piece`, padhne wala, dobara maangna surakshit) kheenchta hai.
    public JsonNode Execute(string cmd, JsonObject args)
    {
        if (cmd == "piece")
            return BigStore.Piece(args["id"]?.GetValue<string>() ?? "",
                args["offset"]?.GetValue<int>() ?? 0, args["len"]?.GetValue<int>() ?? 4096);
        var pieces = args["_pieces"]?.GetValue<bool>() ?? false;
        args.Remove("_pieces");
        var res = ExecuteCore(cmd, args);
        if (!pieces) return res;
        var json = res.ToJsonString();
        return json.Length <= BigStore.InlineLimit ? res : BigStore.Wrap(json);
    }

    // Likhne ki lease: ek window par ek samay ek hi agent likhe (20 s, har
    // action par taaza). Padhna sab kar sakte hain.
    private static readonly Dictionary<IntPtr, (string Agent, DateTime Until)> WriteLease = new();
    [ThreadStatic] private static bool _writing;
    public static void ResetLeases() { lock (WriteLease) WriteLease.Clear(); }
    private static void ClaimWindow(IntPtr handle)
    {
        var me = Activity.Agent;
        lock (WriteLease)
        {
            if (WriteLease.TryGetValue(handle, out var l) && l.Until > DateTime.Now
                && !l.Agent.Equals(me, StringComparison.OrdinalIgnoreCase))
                throw new CommandError("LEASE_BUSY",
                    $"is window ki likhne ki lease \"{l.Agent}\" ke paas hai ({(int)(l.Until - DateTime.Now).TotalSeconds}s) — padh sakte ho, likhne ke liye ruko ya board dekho");
            WriteLease[handle] = (me, DateTime.Now.AddSeconds(20));
        }
    }

    private JsonNode ExecuteCore(string cmd, JsonObject args)
    {
        if (cmd == "status") return Status();
        if (cmd == "board")
        {
            if (args["note"]?.GetValue<string>() is { Length: > 0 } note)
                Activity.AddNote((args["_agent"]?.GetValue<string>() ?? "agent").Trim(), note);
            return Activity.BoardJson();
        }
        // Agent apni soch batata hai — Pause me bhi chalta hai (sirf panel badalta hai).
        if (cmd is "plan" or "narrate") return Plan(args);
        if (cmd == "outcome")
            return Outcomes.Query(args["rid"]?.GetValue<string>() ?? throw new CommandError("bad_args", "rid chahiye"));
        if (cmd == "screenshot_chunk")
            return ShotStore.Chunk(args["shot_id"]?.GetValue<string>() ?? "", args["index"]?.GetValue<int>() ?? -1);
        var agent = (args["_agent"]?.GetValue<string>() ?? "agent").Trim();
        if (agent.Length > 40) agent = agent[..40];
        if (_cfg.BlockedAgents.Contains(agent, StringComparer.OrdinalIgnoreCase))
            throw new CommandError("AGENT_REVOKED", $"\"{agent}\" ka haath malik ne band kiya hai");
        if (_cfg.ReadOnly && !ReadCmds.Contains(cmd))
            throw new CommandError("READ_ONLY", "malik ne sirf-dekhna (read-only) chalu kiya hai — control band hai");
        Activity.SetAgent(agent);
        // Duplicate-rok: wahi _rid dobara aaye to dobara mat chalao.
        _writing = WriteCmds.Contains(cmd);
        var rid = args["_rid"]?.GetValue<string>();
        if (rid != null && !Outcomes.ValidRid(rid)) rid = null;
        if (rid != null && WriteCmds.Contains(cmd) && !Outcomes.TryBegin(rid, out var seen))
            return seen;
        try
        {
            var res = ExecuteInner(cmd, args);
            if (rid != null && WriteCmds.Contains(cmd))
            {
                Outcomes.Finish(rid, res, null);
                if (res is JsonObject o && o["outcome"] == null) o["outcome"] = "sent";
            }
            return res;
        }
        catch (CommandError e)
        {
            if (rid != null && WriteCmds.Contains(cmd)) Outcomes.Finish(rid, null, $"[{e.Code}] {e.Message}");
            if (e.Code is "PERMISSION_TIMEOUT" or "UAC_PENDING" or "BACKGROUND_NEEDS_FOREGROUND" or "WRONG_WINDOW")
                OnNotify?.Invoke("Agent atka: " + e.Message, true);
            throw;
        }
        catch (Exception e)
        {
            if (rid != null && WriteCmds.Contains(cmd)) Outcomes.Finish(rid, null, e.Message);
            throw;
        }
    }

    private JsonNode ExecuteInner(string cmd, JsonObject args)
    {
        if (_isPaused())
            throw new CommandError("PAUSED", "PC par Pause chalu hai — tray se Resume karo");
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
            _ => S("window") ?? S("process") ?? "",
        };
    }

    private JsonObject Plan(JsonObject args)
    {
        string? S(string k) => args[k]?.GetValue<string>();
        if (args["clear"]?.GetValue<bool>() == true) Activity.Clear();
        Activity.SetPlan(S("goal"), S("doing"), S("not_doing"), S("next"), S("using"));
        if (args["done"]?.GetValue<bool>() == true)
            OnNotify?.Invoke("Kaam khatam: " + (S("doing") ?? Activity.Goal), false);
        if (args["stuck"]?.GetValue<bool>() == true)
            OnNotify?.Invoke("Agent atka: " + (S("not_doing") ?? S("doing") ?? ""), true);
        return new JsonObject { ["ok"] = true, ["note"] = "panel par dikh raha hai" };
    }

    private JsonObject Status() => new()
    {
        ["name"] = _cfg.Name,
        ["kind"] = "desktop",
        ["os"] = Environment.OSVersion.VersionString,
        ["paused"] = _isPaused(),
        ["shell_allowed"] = _cfg.AllowShell,
        ["locked"] = Native.IsLocked(),
        ["version"] = Program.Version,
        // Background chaal: window/process do to pattern se bina focus chhine.
        ["background"] = "pattern",
        ["panel"] = "plan command se goal/doing/not_doing/next/using bhejo",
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
            if (_writing) ClaimWindow(fg);
            return (_screen.Capture(), false);
        }
        var match = Native.VisibleWindows().FirstOrDefault(w =>
            (title == null || w.Title.Contains(title, StringComparison.OrdinalIgnoreCase)) &&
            (process == null || w.Process.Equals(process, StringComparison.OrdinalIgnoreCase)));
        if (match == null)
            throw new CommandError("not_found",
                "is naam ki window nahi mili — windows suchi dekho");
        Activity.SetTarget(match.Handle, match.Process, match.Title);
        if (_writing) ClaimWindow(match.Handle);
        var snap = _screen.CaptureWindow(match.Handle);
        return (snap, match.Handle != Native.GetForegroundWindow());
    }

    // Mouse/keyboard ka raasta: sirf malik ki ijazat se (panel par Haan/Na).
    // Ijazat mili to window saamne, aur pakka kiya ki sach me saamne aayi.
    private void GainForeground(ScreenReader.Snapshot snap, string what, JsonObject args)
    {
        if (!(args["allow_foreground"]?.GetValue<bool>() ?? false)) NeedForeground(what);
        var agent = args["_agent"]?.GetValue<string>() ?? "agent";
        Activity.SetPlan(null, null, $"Ijazat ka intezaar: {what}", null, null);
        if (!Permission.Request($"{what} — iske liye \"{snap.Title}\" ko kuch pal saamne laana hoga aur asli mouse/keyboard chalega.", agent))
            throw new CommandError("PERMISSION_DENIED", "malik ne mana kiya — kuch nahi chhua");
        Native.SetForegroundWindow(snap.Handle);
        Thread.Sleep(350);
        if (Native.GetForegroundWindow() != snap.Handle)
            throw new CommandError("FOCUS_FAILED", $"\"{snap.Title}\" saamne nahi aayi (Windows ne roka) — kuch type/click nahi kiya");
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
        var yes = Permission.Request(q.Length > 200 ? q[..200] : q, args["_agent"]?.GetValue<string>() ?? "agent");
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
        // Teesra raasta apne aap: UIA khaali ho to PC par hi screen nichod kar
        // text-naksha (tasveer nahi). Screenshot sabse aakhir me.
        if (snap.Lines.Count == 0 && !(args["no_map"]?.GetValue<bool>() ?? false))
        {
            try { json["map"] = ScreenMap.Map(snap.Handle); }
            catch (CommandError e) { json["map_error"] = $"[{e.Code}] {e.Message}"; }
        }
        return json;
    }

    private JsonObject MapCmd(JsonObject args)
    {
        IntPtr handle;
        if (args["window"] == null && args["process"] == null) handle = Native.GetForegroundWindow();
        else
        {
            var title = args["window"]?.GetValue<string>();
            var process = args["process"]?.GetValue<string>();
            var match = Native.VisibleWindows().FirstOrDefault(w =>
                (title == null || w.Title.Contains(title, StringComparison.OrdinalIgnoreCase)) &&
                (process == null || w.Process.Equals(process, StringComparison.OrdinalIgnoreCase)))
                ?? throw new CommandError("not_found", "is naam ki window nahi mili — windows suchi dekho");
            handle = match.Handle;
        }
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
            var b = ScreenMap.Resolve(mapRef);
            var mx = b.Left + b.Width / 2; var my = b.Top + b.Height / 2;
            Glide(mx, my, Math.Max(8, Math.Min(b.Width, b.Height)));
            return PointerClick(snap, background, mx, my, args["right"]?.GetValue<bool>() ?? false, $"{mapRef} par click", args);
        }
        if (args["ref"]?.GetValue<string>() is string refName) el = _screen.ResolveRef(refName);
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
            // Pattern pehle: cursor/focus chhine bina kaam ho jata hai.
            var fgBefore = Native.GetForegroundWindow();
            if (!right && TryPattern(el))
            {
                _onMarker(cx, cy, false);
                // Kuch app pattern par bhi saamne aa jate hain — background kaam me
                // malik ki window wapas, aur jawab me saaf likha ho.
                var restored = true;
                if (background && Native.GetForegroundWindow() != fgBefore)
                {
                    Thread.Sleep(60);
                    restored = FocusGuard.Restore(fgBefore);
                    Log.Write($"pattern ne focus chheena, wapas: {restored}");
                }
                var res = AfterAction($"tap ho gaya: {name} (pattern, cursor nahi hila)", snap.Handle);
                if (background) res["focus_kept"] = restored;
                return res;
            }
            return PointerClick(snap, background, cx, cy, right, $"\"{name}\" par click", args);
        }
        if (args["x"] != null && args["y"] != null)
        {
            var x = args["x"]!.GetValue<int>();
            var y = args["y"]!.GetValue<int>();
            Glide(x, y);
            return PointerClick(snap, background, x, y, right, "coordinate click", args);
        }
        throw new CommandError("bad_args", "tap ke liye ref, text ya x/y chahiye");
    }

    // Pehle agent ka apna cursor (posted click, asli cursor nahi hilta);
    // na chale to ijazat lekar asli click, aur cursor wapas wahin.
    private JsonObject PointerClick(ScreenReader.Snapshot snap, bool background,
        int x, int y, bool right, string what, JsonObject args)
    {
        var (ok, why) = BackgroundInput.Click(snap.Handle, x, y, right);
        if (ok)
        {
            _onMarker(x, y, false);
            return AfterAction($"{what} ho gaya (agent cursor, aapka cursor nahi hila)", snap.Handle);
        }
        Log.Write($"posted click nahi chala: {why}");
        if (background || !(args["allow_foreground"]?.GetValue<bool>() ?? false))
            GainForeground(snap, what + $" ({why})", args);
        else if (!Permission.Request($"{what} — asli mouse chalega ({why}).", args["_agent"]?.GetValue<string>() ?? "agent"))
            throw new CommandError("PERMISSION_DENIED", "malik ne mana kiya — kuch nahi chhua");
        if (Native.GetForegroundWindow() != snap.Handle)
            throw new CommandError("WRONG_WINDOW", "click se pehle window badal gayi — click nahi kiya");
        _onMarker(x, y, false);
        Input.Click(x, y, right);
        return AfterAction($"{what} ho gaya (asli mouse, ijazat se; cursor wapas rakha)", snap.Handle);
    }

    private static bool TryPattern(AutomationElement el)
    {
        try
        {
            var invoke = el.Patterns.Invoke.PatternOrDefault;
            if (invoke != null) { invoke.Invoke(); return true; }
            var toggle = el.Patterns.Toggle.PatternOrDefault;
            if (toggle != null) { toggle.Toggle(); return true; }
            var select = el.Patterns.SelectionItem.PatternOrDefault;
            if (select != null) { select.Select(); return true; }
            var expand = el.Patterns.ExpandCollapse.PatternOrDefault;
            if (expand != null) { expand.Expand(); return true; }
        }
        catch { /* pattern fail: mouse fallback */ }
        return false;
    }

    private JsonObject Type(JsonObject args)
    {
        var text = args["text"]?.GetValue<string>()
            ?? throw new CommandError("bad_args", "type ke liye text chahiye");
        var append = args["append"]?.GetValue<bool>() ?? false;
        var (snap, background) = CaptureTarget(args);
        EnsureUsable(snap);
        AutomationElement? el = null;
        if (args["ref"]?.GetValue<string>() is string mapRef && ScreenMap.IsMapRef(mapRef))
        {
            var b = ScreenMap.Resolve(mapRef);
            if (background) { GainForeground(snap, $"{mapRef} me type", args); background = false; }
            Glide(b.Left + b.Width / 2, b.Top + b.Height / 2);
            var (posted, _) = BackgroundInput.Click(snap.Handle, b.Left + b.Width / 2, b.Top + b.Height / 2, false);
            if (!posted) Input.Click(b.Left + b.Width / 2, b.Top + b.Height / 2);
            Thread.Sleep(120);
            args.Remove("ref");
        }
        else if (args["ref"]?.GetValue<string>() is string refName) el = _screen.ResolveRef(refName);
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
                    value.SetValue(current + text);
                    if (background && Native.GetForegroundWindow() != fgBefore)
                        FocusGuard.Restore(fgBefore);
                    if (!background) MarkType(el);
                    return AfterAction("type ho gaya (value set)", snap.Handle);
                }
            }
            catch { }
            if (background) { GainForeground(snap, "is field me type", args); background = false; }
            try { el.Focus(); } catch { }
            Thread.Sleep(120);
            if (!append)
            {
                Input.PressCombo("ctrl+a");
                Thread.Sleep(60);
            }
            MarkType(el);
        }
        else
        {
            if (background) { GainForeground(snap, "type (ref ke bina keyboard hi raasta hai)", args); background = false; }
            MarkType(null);
        }
        // Khidki pakki: har chhote tukde se pehle jaancho ki wahi window saamne hai.
        // Galat window me ek akshar bhi nahi.
        var typed = 0;
        foreach (var piece in Chunk(text, 16))
        {
            if (Native.GetForegroundWindow() != snap.Handle)
                throw new CommandError("WRONG_WINDOW",
                    $"type ke beech window badal gayi — {typed}/{text.Length} akshar hi gaye, baaki roke");
            Input.TypeText(piece);
            typed += piece.Length;
        }
        return AfterAction("type ho gaya", snap.Handle);
    }

    private static IEnumerable<string> Chunk(string s, int n)
    {
        for (var i = 0; i < s.Length; i += n) yield return s.Substring(i, Math.Min(n, s.Length - i));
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
        if (args["window"] != null || args["process"] != null)
        {
            var (snap, background) = CaptureTarget(args);
            EnsureUsable(snap);
            if (background) GainForeground(snap, $"key \"{keys}\"", args);
            if (Native.GetForegroundWindow() != snap.Handle)
                throw new CommandError("WRONG_WINDOW", "key se pehle window badal gayi — key nahi dabayi");
        }
        Input.PressCombo(keys);
        return AfterAction($"key dab gayi: {keys}");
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
            var rect = _screen.ResolveRef(refName).BoundingRectangle;
            x = (int)(rect.Left + rect.Width / 2);
            y = (int)(rect.Top + rect.Height / 2);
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
        _onMarker(x, y, false);
        Input.Wheel(x, y, delta);
        return AfterAction($"scroll {direction} ho gaya", snap.Handle);
    }

    private JsonObject Screenshot(JsonObject args)
    {
        var (snap, background) = CaptureTarget(args); // guard/UAC jaanch yahi se
        EnsureUsable(snap);
        Bitmap bitmap;
        Rectangle bounds;
        if (background)
        {
            // Background window ki tasveer bina saamne laye.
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
            bounds = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
            bitmap = new Bitmap(bounds.Width, bounds.Height);
            using var g = Graphics.FromImage(bitmap);
            g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
        }
        using var owned = bitmap;
        // Chhoti tasveer = jawab beech me tootta nahi, raftaar bhi tez.
        var maxW = Math.Clamp(args["max_width"]?.GetValue<int>() ?? 800, 320, 1600);
        var scale = Math.Min(1.0, (double)maxW / bounds.Width);
        var w = (int)(bounds.Width * scale);
        var h = (int)(bounds.Height * scale);
        using var small = new Bitmap(bitmap, w, h);
        using var ms = new MemoryStream();
        var encoder = ImageCodecInfo.GetImageEncoders()
            .First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var encoderParams = new EncoderParameters(1);
        encoderParams.Param[0] = new EncoderParameter(
            System.Drawing.Imaging.Encoder.Quality, (long)Math.Clamp(args["quality"]?.GetValue<int>() ?? 60, 30, 90));
        small.Save(ms, encoder, encoderParams);
        var bytes = ms.ToArray();
        // Tukdon me: jawab chhota rehta hai, beech me tootta nahi.
        var shotId = ShotStore.Put(bytes);
        var first = ShotStore.Chunk(shotId, 0);
        return new JsonObject
        {
            ["format"] = "jpeg",
            ["shot_id"] = shotId,
            ["chunks"] = ShotStore.Chunks(bytes.Length),
            ["bytes"] = bytes.Length,
            ["sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(),
            ["base64"] = first["base64"]!.GetValue<string>(), // sirf pehla tukda
            ["width"] = w,
            ["height"] = h,
            ["screen_width"] = bounds.Width,
            ["screen_height"] = bounds.Height,
            ["window"] = snap.Title,
            ["background"] = background,
        };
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
            var (stayed, restored, win) = QuietLaunch.Launch(name);
            var res = AfterAction(stayed
                ? (restored ? $"{name} khula; usne focus chheena tha, peeche bhej kar aapki window wapas ki" : $"{name} background me khula, aapka focus nahi hila")
                : $"{name} khula par focus wapas nahi la paya — app ne zabardasti saamne aaya");
            res["background"] = stayed;
            res["focus_restored"] = restored;
            if (win != IntPtr.Zero) res["new_window"] = Native.WindowTitle(win);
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
        return AfterAction(background
            ? $"app background me kholne ko kaha: {name} (window focus chhine to app ki marzi hai)"
            : $"app kholne ko kaha: {name}");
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
                var result = Execute(stepCmd, stepArgs);
                // Beech ke kadamon ki poori screen nahi bhejte — token bachat.
                var summary = new JsonObject { ["step"] = i, ["cmd"] = stepCmd, ["ok"] = true };
                if (result is JsonObject obj)
                {
                    if (obj["note"] != null) summary["note"] = obj["note"]!.DeepClone();
                    if (obj["matched"] != null) summary["matched"] = obj["matched"]!.DeepClone();
                    if (obj["exit_code"] != null) summary["exit_code"] = obj["exit_code"]!.DeepClone();
                    if (obj["stdout"] != null) summary["stdout"] = obj["stdout"]!.DeepClone();
                    if (obj["stderr"] != null) summary["stderr"] = obj["stderr"]!.DeepClone();
                    if (i == steps.Count - 1 && obj["lines"] != null)
                    {
                        summary["window"] = obj["window"]?.DeepClone();
                        summary["lines"] = obj["lines"]!.DeepClone();
                        summary["diff"] = obj["diff"]?.DeepClone();
                    }
                }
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
                results.Add(new JsonObject
                {
                    ["step"] = i, ["cmd"] = stepCmd, ["ok"] = false,
                    ["code"] = e.Code, ["error"] = e.Message,
                });
                if (onError == "stop") { ok = false; break; }
            }
        }
        return new JsonObject { ["ok"] = ok, ["results"] = results };
    }

    private JsonObject Windows()
    {
        var arr = new JsonArray();
        foreach (var w in Native.VisibleWindows().Take(60))
        {
            arr.Add(new JsonObject
            {
                ["title"] = w.Title,
                ["process"] = w.Process,
                ["guarded"] = Guard.IsBlocked(w.Process, w.Title),
            });
        }
        return new JsonObject { ["windows"] = arr };
    }

    private JsonObject FocusWindow(JsonObject args)
    {
        var title = args["title"]?.GetValue<string>();
        var process = args["process"]?.GetValue<string>();
        var match = Native.VisibleWindows().FirstOrDefault(w =>
            (title == null || w.Title.Contains(title, StringComparison.OrdinalIgnoreCase)) &&
            (process == null || w.Process.Equals(process, StringComparison.OrdinalIgnoreCase)));
        if (match == null)
            throw new CommandError("not_found", "is naam ki window nahi mili — windows suchi dekho");
        if (Guard.IsBlocked(match.Process, match.Title))
            throw new CommandError("GUARD_BLOCKED", $"\"{match.Title}\" par haath band hai");
        Native.SetForegroundWindow(match.Handle);
        Thread.Sleep(400);
        return AfterAction($"window saamne aa gayi: {match.Title}");
    }

    private static string SafeName(AutomationElement el)
    {
        try { return el.Name ?? el.ControlType.ToString(); }
        catch { return "element"; }
    }
}
