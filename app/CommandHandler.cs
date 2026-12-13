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

    public JsonNode Execute(string cmd, JsonObject args)
    {
        if (cmd == "status") return Status();
        // Agent apni soch batata hai — Pause me bhi chalta hai (sirf panel badalta hai).
        if (cmd is "plan" or "narrate") return Plan(args);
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
            return (_screen.Capture(), false);
        }
        var match = Native.VisibleWindows().FirstOrDefault(w =>
            (title == null || w.Title.Contains(title, StringComparison.OrdinalIgnoreCase)) &&
            (process == null || w.Process.Equals(process, StringComparison.OrdinalIgnoreCase)));
        if (match == null)
            throw new CommandError("not_found",
                "is naam ki window nahi mili — windows suchi dekho");
        Activity.SetTarget(match.Handle, match.Process, match.Title);
        var snap = _screen.CaptureWindow(match.Handle);
        return (snap, match.Handle != Native.GetForegroundWindow());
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
        return json;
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
        var allowForeground = args["allow_foreground"]?.GetValue<bool>() ?? false;
        if (background && allowForeground)
        {
            Native.SetForegroundWindow(snap.Handle);
            Thread.Sleep(350);
            background = false;
        }
        AutomationElement? el = null;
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
            // Pattern pehle: cursor/focus chhine bina kaam ho jata hai.
            if (!right && TryPattern(el))
            {
                if (!background) _onMarker(cx, cy, false);
                return AfterAction($"tap ho gaya: {name}", snap.Handle);
            }
            if (background) NeedForeground($"\"{name}\" par click");
            _onMarker(cx, cy, false);
            Input.Click(cx, cy, right);
            return AfterAction($"tap ho gaya: {name}", snap.Handle);
        }
        if (args["x"] != null && args["y"] != null)
        {
            if (background) NeedForeground("coordinate click");
            var x = args["x"]!.GetValue<int>();
            var y = args["y"]!.GetValue<int>();
            _onMarker(x, y, false);
            Input.Click(x, y, right);
            return AfterAction("coordinate tap ho gaya", snap.Handle);
        }
        throw new CommandError("bad_args", "tap ke liye ref, text ya x/y chahiye");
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
        var allowForeground = args["allow_foreground"]?.GetValue<bool>() ?? false;
        if (background && allowForeground)
        {
            Native.SetForegroundWindow(snap.Handle);
            Thread.Sleep(350);
            background = false;
        }
        AutomationElement? el = null;
        if (args["ref"]?.GetValue<string>() is string refName) el = _screen.ResolveRef(refName);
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
                    value.SetValue(current + text);
                    if (!background) MarkType(el);
                    return AfterAction("type ho gaya (value set)", snap.Handle);
                }
            }
            catch { }
            if (background) NeedForeground("is field me type");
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
            if (background) NeedForeground("type (ref ke bina keyboard hi raasta hai)");
            MarkType(null);
        }
        Input.TypeText(text);
        return AfterAction("type ho gaya", snap.Handle);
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
            if (background && !(args["allow_foreground"]?.GetValue<bool>() ?? false))
                NeedForeground($"key \"{keys}\"");
            if (background)
            {
                Native.SetForegroundWindow(snap.Handle);
                Thread.Sleep(350);
            }
        }
        Input.PressCombo(keys);
        return AfterAction($"key dab gayi: {keys}");
    }

    private JsonObject Scroll(JsonObject args)
    {
        var direction = args["direction"]?.GetValue<string>() ?? "down";
        var (snap, background) = CaptureTarget(args);
        EnsureUsable(snap);
        if (background && !(args["allow_foreground"]?.GetValue<bool>() ?? false))
            NeedForeground("scroll");
        if (background)
        {
            Native.SetForegroundWindow(snap.Handle);
            Thread.Sleep(350);
        }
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
        var scale = Math.Min(1.0, 960.0 / bounds.Width);
        var w = (int)(bounds.Width * scale);
        var h = (int)(bounds.Height * scale);
        using var small = new Bitmap(bitmap, w, h);
        using var ms = new MemoryStream();
        var encoder = ImageCodecInfo.GetImageEncoders()
            .First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var encoderParams = new EncoderParameters(1);
        encoderParams.Param[0] = new EncoderParameter(
            System.Drawing.Imaging.Encoder.Quality, 65L);
        small.Save(ms, encoder, encoderParams);
        return new JsonObject
        {
            ["format"] = "jpeg",
            ["base64"] = Convert.ToBase64String(ms.ToArray()),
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
        try
        {
            // Background: window khule par focus na chhine (har app maanta nahi).
            if (!background || !Native.ShellOpenNoActivate(name))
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
