using System.Text.Json.Nodes;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;

namespace HarkDesktop;

// Screen ka dhacha: saamne wali window ka chhanta UIA tree,
// ek-line ref roop me — @e12 [button] "Save" tap
// Bounds PC par rehte hain; ref se tap/type hota hai.
// Har action ke jawab me badla hissa (diff) jata hai.
public sealed class ScreenReader : IDisposable
{
    private readonly UIA3Automation _automation = new();
    private Dictionary<string, AutomationElement> _refs = new();
    private IntPtr _refsHandle;
    private List<string> _lastLines = new();
    private string _lastWindowKey = "";

    private static readonly HashSet<ControlType> Interactive = new()
    {
        ControlType.Button, ControlType.Edit, ControlType.ComboBox,
        ControlType.CheckBox, ControlType.RadioButton, ControlType.Hyperlink,
        ControlType.MenuItem, ControlType.TabItem, ControlType.ListItem,
        ControlType.TreeItem, ControlType.DataItem, ControlType.Slider,
        ControlType.Spinner, ControlType.SplitButton, ControlType.Document,
    };

    public sealed record Snapshot(
        IntPtr Handle, string Title, string Process, uint Pid,
        List<string> Lines, Dictionary<string, AutomationElement> Refs);

    public Snapshot Capture()
    {
        var handle = Native.GetForegroundWindow();
        if (handle == IntPtr.Zero)
            throw new CommandError("no_window", "saamne koi window nahi hai");
        return CaptureWindow(handle);
    }

    // Kisi bhi window ka dhacha — saamne laye bina (background kaam).
    // Padhna focus/cursor kabhi nahi chheenta.
    public Snapshot CaptureWindow(IntPtr handle)
    {
        var snap = CaptureOnce(handle);
        // Chromium/Electron pehli UIA maang par accessibility jagata hai —
        // pehli baar khaali aaye to zara ruk kar ek baar aur.
        if (snap.Lines.Count == 0 && BackgroundInput.IsChromium(handle))
        {
            ScreenMap.WakeChromium(handle); // render widget ko UIA client ka sandesh
            Thread.Sleep(700);
            snap = CaptureOnce(handle);
        }
        return snap;
    }

    // Khaali dhache ki saaf wajah (jhootha "kuch nahi hai" nahi).
    public static string EmptyReason(IntPtr handle)
    {
        if (Native.IsIconic(handle))
            return "window minimize hai — Windows minimize window ka dhacha nahi deta; focus_window ya screenshot ke bina restore karo";
        if (BackgroundInput.IsChromium(handle))
            return "Chromium/Electron window ka accessibility tree khaali hai (app ne band rakha ya window poori dhaki hai). Hal: window ek baar dikhao, ya app ko --force-renderer-accessibility se kholo; tab tak screenshot se dekho";
        return "is app ne UIA me kuch nahi diya (custom-drawn/game/canvas) — screenshot se dekho";
    }

    private Snapshot CaptureOnce(IntPtr handle)
    {
        var background = handle != Native.GetForegroundWindow();
        var title = Native.WindowTitle(handle);
        var (pid, process) = Native.WindowProcess(handle);
        if (Guard.IsUac(process))
            throw new CommandError("UAC_PENDING",
                "UAC (admin ijazat) wali khidki khuli hai — ye main click nahi kar sakta, PC wale ko haan/na karna hoga");
        if (Guard.IsBlocked(process, title))
            throw new CommandError("GUARD_BLOCKED",
                $"suraksha rok: \"{title}\" ({process}) par haath band hai — banking/password-manager/Windows Security par control nahi chalta");

        // v0.6.6: Chromium/Electron builds its UIA tree only after a client
        // asks. Wake it once, then give the tree a moment to fill in.
        var woke = ChromiumA11y.Wake(handle);

        AutomationElement root;
        try { root = _automation.FromHandle(handle); }
        catch (Exception e)
        {
            throw new CommandError("tree_failed", $"window ka dhacha nahi mila: {e.Message}");
        }

        var lines = new List<string>();
        var refs = new Dictionary<string, AutomationElement>();
        Walk(root, background, lines, refs);
        for (var i = 0; woke && i < 5 && TreeHeuristics.IsTiny(lines, title); i++)
        {
            Thread.Sleep(300);
            lines.Clear(); refs.Clear();
            try { root = _automation.FromHandle(handle); } catch { break; }
            Walk(root, background, lines, refs);
        }

        // UWP (Calculator, Settings...): ApplicationFrameHost sirf frame deta
        // hai; asal app andar ki CoreWindow me hai — use alag se padho.
        if (TreeHeuristics.IsTiny(lines, title))
        {
            foreach (var inner in Native.ChildWindows(handle, "Windows.UI.Core.CoreWindow"))
            {
                try
                {
                    var innerRoot = _automation.FromHandle(inner);
                    Walk(innerRoot, background, lines, refs);
                    var (_, innerProc) = Native.WindowProcess(inner);
                    if (innerProc.Length > 0 && !innerProc.Equals(process, StringComparison.OrdinalIgnoreCase))
                        process = innerProc + " (UWP)";
                }
                catch { /* suspended UWP: OCR fallback upar se */ }
            }
        }

        // Khaali Notepad/editor: document ka naam khaali hota hai aur kabhi
        // dhache me nahi aata. Win32 editor child se pakka editor ref do.
        if (!TreeHeuristics.HasEditor(lines))
        {
            foreach (var ed in Native.EditorChildren(handle).Take(2))
            {
                try
                {
                    var el = _automation.FromHandle(ed);
                    var refName = "@e" + (refs.Count + 1);
                    refs[refName] = el;
                    var value = ReadValue(el) ?? "";
                    var shown = value.Length == 0 ? "(khaali editor)" : value.Length > 60 ? value[..60] + "…" : value;
                    lines.Add($"{refName} [document] \"{shown}\" type");
                }
                catch { }
            }
        }
        lock (_gate) { _refs = refs; _refsHandle = handle; }
        return new Snapshot(handle, title, process, pid, lines, refs);
    }

    private readonly object _gate = new();

    private static void Walk(AutomationElement root, bool background, List<string> lines,
        Dictionary<string, AutomationElement> refs)
    {
        var visited = 0;
        var queue = new Queue<(AutomationElement El, int Depth)>();
        queue.Enqueue((root, 0));
        while (queue.Count > 0 && lines.Count < 300 && visited < 4000)
        {
            var (el, depth) = queue.Dequeue();
            visited++;
            try
            {
                var line = Describe(el, background);
                if (line != null)
                {
                    var refName = "@e" + (refs.Count + 1);
                    refs[refName] = el;
                    lines.Add(refName + " " + line);
                }
                if (depth < 14)
                    foreach (var child in el.FindAllChildren())
                        queue.Enqueue((child, depth + 1));
            }
            catch { /* stale element: chhod do */ }
        }
    }

    // Element ka likha text padho (Value, warna Text pattern). Password kabhi nahi.
    public static string? ReadValue(AutomationElement el)
    {
        try
        {
            if (el.Properties.IsPassword.ValueOrDefault) return null;
            var v = el.Patterns.Value.PatternOrDefault;
            if (v != null) return v.Value.ValueOrDefault ?? "";
            var t = el.Patterns.Text.PatternOrDefault;
            if (t != null) return t.DocumentRange.GetText(100000) ?? "";
        }
        catch { }
        return null;
    }

    // Keyboard type ke baad: window ke focused element ka text.
    public string? FocusedText(IntPtr handle)
    {
        try
        {
            var f = _automation.FocusedElement();
            if (f == null) return null;
            uint pid = 0;
            try { pid = (uint)f.Properties.ProcessId.ValueOrDefault; } catch { }
            var (fpid, _) = Native.WindowProcess(handle);
            if (pid != 0 && pid != fpid) return null;
            return ReadValue(f);
        }
        catch { return null; }
    }

    // Ref ke bina type: window me ek hi likhne layak editor ho to wahi.
    public AutomationElement? SingleEditor(Snapshot snap)
    {
        var eds = snap.Refs.Values.Where(e =>
        {
            try
            {
                var ct = e.ControlType;
                if (ct != ControlType.Edit && ct != ControlType.Document) return false;
                if (e.Properties.IsPassword.ValueOrDefault) return false;
                var v = e.Patterns.Value.PatternOrDefault;
                return v != null && !v.IsReadOnly.ValueOrDefault;
            }
            catch { return false; }
        }).ToList();
        return eds.Count == 1 ? eds[0] : null;
    }

    private static string? Describe(AutomationElement el, bool background)
    {
        // Peeche wali window me UIA aksar sab ko "offscreen" bata deta hai
        // (dhaki hui) — isi se khaali lines aati thi. Background me rect par chalo.
        if (!background && el.IsOffscreen) return null;
        var rect = el.BoundingRectangle;
        if (rect.Width <= 0 || rect.Height <= 0) return null;
        var type = el.ControlType;
        var name = (el.Name ?? "").Trim();
        var isInteractive = Interactive.Contains(type);
        if (!isInteractive && name.Length == 0) return null;
        if (!isInteractive && type != ControlType.Text && type != ControlType.HeaderItem
            && type != ControlType.StatusBar)
            return null;

        var role = type.ToString().ToLowerInvariant();
        var label = name.Length > 80 ? name[..80] + "…" : name;
        var suffix = "";
        if (type == ControlType.Edit || type == ControlType.Document)
        {
            var isPassword = false;
            try { isPassword = el.Properties.IsPassword.ValueOrDefault; } catch { }
            suffix = isPassword ? " type [password — text kabhi bahar nahi]" : " type";
            // Value sirf tab, jab password na ho aur chhota ho.
            if (!isPassword)
            {
                try
                {
                    var value = el.Patterns.Value.PatternOrDefault?.Value.ValueOrDefault?.Trim();
                    if (!string.IsNullOrEmpty(value) && value.Length <= 60 && value != name)
                        suffix += $" value=\"{value}\"";
                }
                catch { }
            }
        }
        else if (isInteractive) suffix = " tap";
        if (!el.IsEnabled) suffix += " [band]";
        try
        {
            var toggle = el.Patterns.Toggle.PatternOrDefault;
            if (toggle != null) suffix += $" [{toggle.ToggleState.Value.ToString().ToLowerInvariant()}]";
        }
        catch { }
        return $"[{role}] \"{label}\"{suffix}";
    }

    // Screen jawab + pichli screen se diff (wahi window ho tab).
    public JsonObject ScreenJson(Snapshot snap)
    {
        var key = snap.Process + "|" + snap.Title;
        var added = new List<string>();
        var removed = new List<string>();
        if (_lastWindowKey == key)
        {
            var before = _lastLines.Select(StripRef).ToHashSet();
            var after = snap.Lines.Select(StripRef).ToHashSet();
            added = snap.Lines.Where(l => !before.Contains(StripRef(l))).Take(60).ToList();
            removed = _lastLines.Where(l => !after.Contains(StripRef(l)))
                .Select(StripRef).Take(60).ToList();
        }
        _lastLines = snap.Lines;
        _lastWindowKey = key;
        return new JsonObject
        {
            ["window"] = snap.Title,
            ["process"] = snap.Process,
            ["lines"] = new JsonArray(snap.Lines.Select(l => (JsonNode)l).ToArray()),
            ["diff"] = new JsonObject
            {
                ["added"] = new JsonArray(added.Select(l => (JsonNode)l).ToArray()),
                ["removed"] = new JsonArray(removed.Select(l => (JsonNode)l).ToArray()),
            },
            ["settled"] = true,
            ["empty_reason"] = snap.Lines.Count == 0 ? EmptyReason(snap.Handle) : null,
        };
    }

    private static string StripRef(string line)
    {
        var i = line.IndexOf(' ');
        return i > 0 ? line[(i + 1)..] : line;
    }

    // Ref sirf ISI agent ki pichli screen ka, aur ISI window ka. Window badli
    // ho to saaf error — dusri window ke element par click kabhi nahi.
    public AutomationElement ResolveRef(string refName, IntPtr expectHandle = default)
    {
        var key = refName.StartsWith("@") ? refName : "@" + refName;
        lock (_gate)
        {
            if (expectHandle != IntPtr.Zero && _refsHandle != IntPtr.Zero && _refsHandle != expectHandle)
                throw new CommandError("stale_ref",
                    $"{key} dusri window ki screen ka hai — is window ki screen padho, phir taaza ref do");
            if (_refs.TryGetValue(key, out var el))
            {
                try { _ = el.BoundingRectangle; return el; }
                catch { throw new CommandError("stale_ref", $"{key} ab screen par nahi raha — screen dobara padho"); }
            }
        }
        throw new CommandError("ref_not_found",
            $"{key} is screen par nahi hai — pehle screen padho, phir taaza ref se tap karo");
    }

    public AutomationElement? FindByText(Snapshot snap, string text)
    {
        AutomationElement? contains = null;
        foreach (var (refName, el) in snap.Refs)
        {
            string name;
            try { name = (el.Name ?? "").Trim(); } catch { continue; }
            if (name.Equals(text, StringComparison.OrdinalIgnoreCase)) return el;
            if (contains == null && name.Contains(text, StringComparison.OrdinalIgnoreCase))
                contains = el;
        }
        return contains;
    }

    public void Dispose() => _automation.Dispose();
}
