using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace HarkDesktop;

// Agent kya kar raha hai — ek hi jagah. Do sraut:
//  1) agent khud batata hai (command "plan"): abhi kya, kya nahi, aage kya
//  2) app khud likhta hai: har command, kis window/app/browser par, kitna samay
// Panel isi ko dikhata hai. Thread-safe: relay thread likhta, UI padhta.
public static class Activity
{
    public sealed record ToolUse(DateTime At, string Cmd, string Detail, long Ms, bool Ok, string Agent = "");
    // Har agent ka apna hissa ab Agents (Core) me hai — yahan sirf panel ke liye.
    public static List<Agents.State> ActiveAgents(int minutes = 15) => Agents.Active(minutes);
    public static void AddNote(string agent, string text) => Agents.AddNote(agent, text);
    public static System.Text.Json.Nodes.JsonObject BoardJson() => Agents.BoardJson();

    private static readonly object Gate = new();
    private static readonly LinkedList<ToolUse> Tools = new();
    private const int MaxTools = 60;

    public static string Doing { get; private set; } = "";
    public static string NotDoing { get; private set; } = "";
    public static string Next { get; private set; } = "";
    public static string Goal { get; private set; } = "";
    public static string Using { get; private set; } = "";      // agent ki apni baat: "Chrome + Muse extension"
    public static string Agent { get; private set; } = "";
    public static void SetAgent(string agent)
    {
        if (agent == Agent) return;
        Agent = agent;
        Changed?.Invoke();
    }
    public static string TargetApp { get; private set; } = "";  // app khud: "Chrome — GitHub"
    public static string TargetKind { get; private set; } = ""; // browser / terminal / app / files
    public static IntPtr TargetHandle { get; private set; }
    public static DateTime LastUpdate { get; private set; } = DateTime.MinValue;

    public static event Action? Changed;

    public static void SetPlan(string? goal, string? doing, string? notDoing,
        string? next, string? usingWhat)
    {
        lock (Gate)
        {
            if (goal != null) Goal = Clip(goal, 160);
            if (doing != null) Doing = Clip(doing, 220);
            if (notDoing != null) NotDoing = Clip(notDoing, 220);
            if (next != null) Next = Clip(next, 260);
            if (usingWhat != null) Using = Clip(usingWhat, 120);
            LastUpdate = DateTime.Now;
        }
        // Isi command ke agent ke apne hisse me (dusre agent ke upar nahi).
        Agents.SetPlan(Agents.Current, goal, doing, notDoing, next, usingWhat);
        Changed?.Invoke();
    }

    public static void SetTarget(IntPtr handle, string process, string title)
    {
        lock (Gate)
        {
            TargetHandle = handle;
            TargetKind = KindOf(process);
            var label = FriendlyName(process);
            var t = Clip(title, 60);
            TargetApp = t.Length > 0 && !t.Equals(label, StringComparison.OrdinalIgnoreCase)
                ? $"{label} — {t}" : label;
        }
        Agents.SetTarget(Agents.Current, (long)handle, TargetApp);
        Changed?.Invoke();
    }

    public static void SetTargetText(string kind, string label)
    {
        lock (Gate)
        {
            TargetHandle = IntPtr.Zero;
            TargetKind = kind;
            TargetApp = Clip(label, 80);
        }
        Agents.SetTarget(Agents.Current, 0, TargetApp);
        Changed?.Invoke();
    }

    public static void AddTool(string cmd, string detail, long ms, bool ok)
    {
        lock (Gate)
        {
            // Purana upar, naya neeche (panel neeche khiskta jaata hai).
            Tools.AddLast(new ToolUse(DateTime.Now, cmd, Clip(detail, 70), ms, ok, Agents.Current));
            while (Tools.Count > MaxTools) Tools.RemoveFirst();
        }
        Changed?.Invoke();
    }

    public static List<ToolUse> RecentTools()
    {
        lock (Gate) return Tools.ToList();
    }

    public static void Clear()
    {
        lock (Gate)
        {
            Goal = Doing = NotDoing = Next = Using = "";
            Tools.Clear();
        }
        Changed?.Invoke();
    }

    private static readonly string[] Browsers =
        { "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "comet", "thorium" };
    private static readonly string[] Terminals =
        { "windowsterminal", "cmd", "powershell", "pwsh", "conhost", "wt" };

    public static string KindOf(string process)
    {
        var p = process.ToLowerInvariant();
        if (Browsers.Any(b => p == b || p.StartsWith(b))) return "browser";
        if (Terminals.Contains(p)) return "terminal";
        if (p == "explorer") return "files";
        return "app";
    }

    public static string FriendlyName(string process) => process.ToLowerInvariant() switch
    {
        "chrome" => "Chrome",
        "msedge" => "Edge",
        "firefox" => "Firefox",
        "brave" => "Brave",
        "opera" => "Opera",
        "vivaldi" => "Vivaldi",
        "explorer" => "File Explorer",
        "windowsterminal" or "wt" => "Terminal",
        "cmd" => "Command Prompt",
        "powershell" or "pwsh" => "PowerShell",
        "code" => "VS Code",
        "winword" => "Word",
        "excel" => "Excel",
        "powerpnt" => "PowerPoint",
        "notepad" => "Notepad",
        "whatsapp" => "WhatsApp",
        "" => "Desktop",
        var other => char.ToUpperInvariant(other[0]) + other[1..],
    };

    private static string Clip(string s, int max)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}

// Live panel: kona-chipka, hamesha upar, kabhi focus nahi chheenta.
// Saaf card: Lakshya, Abhi, Kahaan, Kya nahi, Aage ki soch, Tools.
// Halkaapan: koi timer nahi — sirf Activity.Changed par dobara rangta hai
// (250ms me ek baar se zyada nahi), aur sirf jab dikh raha ho.
public sealed class ActivityPanel : Form
{
    private int W = 360;                       // chhota/bada: header ka ⤢ button
    private const int Pad = 16;
    private readonly System.Windows.Forms.Timer _coalesce = new() { Interval = 250 };
    private readonly System.Windows.Forms.Timer _spin = new() { Interval = 60 };
    private readonly Func<bool> _working;
    private readonly Func<bool> _paused;
    private readonly Action _togglePause;
    private bool _dirty;
    private float _spinAngle;
    private Rectangle _pauseRect, _closeRect, _sizeRect, _yesRect, _leaseRect, _noRect,
        _revokeRect, _readRect, _updateRect, _minRect, _gearRect, _gripRect, _jumpRect,
        _toolsRect, _folderRect, _logRect, _unblockRect;
    private readonly List<(Rectangle Rect, string Agent)> _agentRects = new();
    private readonly List<(Rectangle Rect, string Agent)> _taskRects = new();
    private readonly HashSet<string> _tasksClosed = new(StringComparer.OrdinalIgnoreCase);
    private bool _compact, _settings, _resizing;
    private string _resizeEdge = "";      // l/r/b/bl/br — har disha me chhota-bada
    private Rectangle _resizeStart;
    private Point _resizeMouse;
    private int? _userH;                  // malik ne lambai tay ki to wahi; double-click grip = auto
    private int _toolScroll;               // purana hisaab (selftest); asal scroll _scrollY hai
    private const int ToolRows = 10;
    // v0.6.5 malik ki baat: panel aakaar STHIR rahe — agent badhein to
    // panel bada na ho, andar scroll ho. Malik khud resize kare to ho.
    public const int DefaultH = 580;
    private int _scrollY;                  // body kitna upar khiska hai
    private int _contentH;                 // poori saamagri ki lambai
    private const int HeaderH = 52;        // sir sthir, body scroll hoti hai
    public int ContentHeight => _contentH;
    public int ScrollY { get => _scrollY; set { _scrollY = Math.Clamp(value, 0, Math.Max(0, _contentH - (Height - HeaderH))); Invalidate(); } }
    private readonly System.Windows.Forms.Timer _snap = new() { Interval = 15 };
    private Point _snapFrom, _snapTo;
    private DateTime _snapStart;
    public Action? Minimized;              // panel chhupa, H button par wapas
    public Action? Closed;                 // cross: chhupa, kaam background me chalta rahe
    public Action? OpenFolder, OpenLog;
    public Func<List<string>>? BlockedList;
    public Action? UnblockAll;
    public Action? UpdateClicked;
    public Func<bool>? ReadOnlyState;
    public Action? ToggleReadOnly;
    public string UpdateText = "";
    private bool _dragging;
    private Point _dragFrom;

    public Action<Point>? Moved;

    public ActivityPanel(Func<bool> working, Func<bool> paused, Action togglePause)
    {
        _working = working;
        _paused = paused;
        _togglePause = togglePause;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        // TopMost property Show par window ko activate kar deta hai (WinForms ki
        // purani aadat) — isliye topmost sirf CreateParams se, bina focus chhine.
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.PanelBg;
        DoubleBuffered = true;
        Size = new Size(W, 420);
        Text = "HarkDesktop — Live";
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        Activity.Changed += () => { _dirty = true; };
        Agents.Changed += () => { _dirty = true; };
        Permission.Changed += () => { _dirty = true; };
        _coalesce.Tick += (_, _) =>
        {
            if (Permission.LeaseActive) _dirty = true;
            if (!_dirty || !Visible) return;
            _dirty = false;
            Relayout();
        };
        _coalesce.Start();
        // Mouse wheel / kinare se lambai: Ctrl+wheel par chaudai badlo.
        MouseWheel += (_, e) =>
        {
            if ((ModifierKeys & Keys.Control) != 0)
            {
                W = Math.Clamp(W + Math.Sign(e.Delta) * 30, 280, 620);
                Width = W;
                Relayout();
                return;
            }
            // List lambi ho to panel ke andar scroll — aakaar wahi rehta hai.
            var maxScroll = Math.Max(0, _contentH - (Height - HeaderH));
            _scrollY = Math.Clamp(_scrollY - Math.Sign(e.Delta) * 56, 0, maxScroll);
            Invalidate();
        };
        // Chhodne par panel narmi se wapas screen ke andar (ease-out, 220 ms).
        _snap.Tick += (_, _) =>
        {
            var t = Math.Min(1.0, (DateTime.Now - _snapStart).TotalMilliseconds / 220.0);
            var e = 1 - Math.Pow(1 - t, 3);
            Location = new Point((int)(_snapFrom.X + (_snapTo.X - _snapFrom.X) * e),
                (int)(_snapFrom.Y + (_snapTo.Y - _snapFrom.Y) * e));
            if (t >= 1) { _snap.Stop(); Moved?.Invoke(Location); }
        };
        _spin.Tick += (_, _) =>
        {
            if (!Visible) return;
            _spinAngle = (_spinAngle + 18) % 360;
            Invalidate(new Rectangle(Pad - 2, Pad - 2, 24, 24));
        };
    }

    protected override bool ShowWithoutActivation => true;

    // Gol kinare sach me: khidki ka aakaar hi gol (demo jaisa sheesha).
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (Width < 40 || Height < 40) return;
        var old = Region;
        Region = new Region(Theme.Rounded(new Rectangle(0, 0, Width, Height), 18));
        old?.Dispose();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008; // NOACTIVATE | TOOLWINDOW | TOPMOST
            cp.ClassStyle |= 0x00020000;           // CS_DROPSHADOW
            return cp;
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            var round = 2; // DWMWCP_ROUND (Windows 11; purane Windows par chupchaap nahi)
            DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));
            var dark = 1;
            DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
            var backdrop = 3; // DWMWA_SYSTEMBACKDROP_TYPE=38, DWMSBT_TRANSIENTWINDOW (Acrylic)
            DwmSetWindowAttribute(Handle, 38, ref backdrop, sizeof(int));
        }
        catch { }
    }

    public void ShowAt(Point? saved)
    {
        Relayout();
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        var p = saved ?? new Point(wa.Right - W - 16, wa.Bottom - Height - 16);
        var vs = SystemInformation.VirtualScreen;
        Location = new Point(Math.Clamp(p.X, vs.Left, vs.Right - W),
            Math.Clamp(p.Y, vs.Top, Math.Max(vs.Top, vs.Bottom - Height)));
        if (!Visible) Show();
    }

    public void SetWorking(bool working)
    {
        if (working && !_spin.Enabled) _spin.Start();
        if (!working && _spin.Enabled) _spin.Stop();
        _dirty = true;
    }

    // Lambai STHIR (v0.6.5): agent/task badhne par panel bada nahi hota,
    // saamagri andar scroll hoti hai. Malik resize kare to uski lambai.
    private void Relayout()
    {
        using var g = CreateGraphics();
        _contentH = Measure(g, draw: false);
        var wa = Screen.FromControl(this).WorkingArea;
        var h = _userH ?? (_compact ? 240 : DefaultH);
        h = Math.Clamp(h, 200, Math.Max(240, wa.Height - 24));
        var maxScroll = Math.Max(0, _contentH - (h - HeaderH));
        _scrollY = Math.Clamp(_scrollY, 0, maxScroll);
        if (Height != h)
        {
            var bottom = Bottom;
            Height = h;
            if (Visible) Top = Math.Max(SystemInformation.VirtualScreen.Top, bottom - h);
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if (_contentH <= 0) { using var mg = CreateGraphics(); _contentH = Measure(mg, draw: false); }
        var totalH = Math.Clamp(HeaderH + _contentH, Height, 6000);
        using var bmp = new Bitmap(Math.Max(1, Width), totalH);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            Measure(g, draw: true);
        }
        // Sir sthir, body scroll ke hisaab se kata hua tukda — poora content
        // ek saath khiskta hai, koi text chipka/ghost nahi rehta.
        e.Graphics.DrawImage(bmp, new Rectangle(0, 0, Width, HeaderH),
            new Rectangle(0, 0, Width, HeaderH), GraphicsUnit.Pixel);
        var viewH = Height - HeaderH;
        if (viewH > 0)
            e.Graphics.DrawImage(bmp, new Rectangle(0, HeaderH, Width, viewH),
                new Rectangle(0, HeaderH + _scrollY, Width, viewH), GraphicsUnit.Pixel);
        // Scrollbar + grip asal khidki par (bitmap me nahi).
        if (_contentH > viewH && viewH > 40)
        {
            var track = new Rectangle(Width - 8, HeaderH + 6, 4, viewH - 30);
            using (var tp = Theme.Rounded(track, 2))
            using (var tb = new SolidBrush(Color.FromArgb(60, Theme.PanelHi))) e.Graphics.FillPath(tb, tp);
            var thumbH = Math.Max(28, track.Height * viewH / _contentH);
            var thumbY = track.Top + (track.Height - thumbH) * _scrollY / Math.Max(1, _contentH - viewH);
            using var hp = Theme.Rounded(new Rectangle(track.X, thumbY, 4, thumbH), 2);
            using var hb = new SolidBrush(Theme.PanelAccent);
            e.Graphics.FillPath(hb, hp);
        }
        using (var bp = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 18))
        using (var pen = new Pen(Theme.PanelBorder, 1.2f)) e.Graphics.DrawPath(pen, bp);
        DrawGrip(e.Graphics, Height - 30);
    }

    private int Measure(Graphics g, bool draw)
    {
        var y = Pad;
        var inner = W - Pad * 2;
        var working = _working();
        var paused = _paused();

        // --- Sir: haalat bindu/spinner + naam + Pause + band
        if (draw)
        {
            // Gehra sheesha: upar halki roshni se neeche gehra, gol kinare.
            g.Clear(Theme.PanelBgBottom);
            var full = new Rectangle(0, 0, Width, Math.Max(Height, HeaderH + _contentH));
            using (var path = Theme.Rounded(full, 18))
            {
                using var grad = new LinearGradientBrush(full, Theme.PanelBgTop, Theme.PanelBgBottom, 90f);
                g.FillPath(grad, path);
                using var border = new Pen(Theme.PanelBorder, 1.2f);
                g.DrawPath(border, path);
            }
            // Sheeshe ki upari chamak: sir ke neeche patli roshni line.
            using (var hi = new Pen(Color.FromArgb(70, Theme.PanelHi)))
                g.DrawLine(hi, Pad, HeaderH - 4, W - Pad, HeaderH - 4);
            var dotColor = Theme.StateColor("paired", paused, working);
            if (working && !paused)
            {
                using var track = new Pen(Color.FromArgb(60, Theme.PanelAccent), 2.5f);
                using var arc = new Pen(Theme.PanelAccent, 2.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawEllipse(track, Pad, y + 1, 18, 18);
                g.DrawArc(arc, Pad, y + 1, 18, 18, _spinAngle, 100);
            }
            else
            {
                using var dot = new SolidBrush(dotColor);
                g.FillEllipse(dot, Pad + 4, y + 5, 10, 10);
            }
            using var title = new Font("Segoe UI Semibold", 13f);
            TextRenderer.DrawText(g, "Hark Live", title, new Point(Pad + 26, y - 1), Theme.PanelText);
            var sub = paused ? "Pause" : working ? "kaam" : "taiyaar";
            using var small = new Font("Segoe UI", 8.5f);
            var titleW = TextRenderer.MeasureText("Hark Live", title).Width;
            var subLeft = Pad + 26 + titleW;
            var subRight = W - Pad - 20 - 22 - 22 - 24 - 76; // Pause pill se pehle ruk jao
            TextRenderer.DrawText(g, "· " + sub, small, new Rectangle(subLeft, y + 2, Math.Max(0, subRight - subLeft), 18),
                paused ? Theme.Danger : working ? Theme.PanelAccent : Theme.PanelMuted,
                TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);

            // Daayen se: × band (background chalta rahe), □ chhota/bada, – minimize, ⚙ settings, Pause.
            _closeRect = new Rectangle(W - Pad - 20, y, 20, 20);
            _sizeRect = new Rectangle(_closeRect.Left - 22, y, 20, 20);
            _minRect = new Rectangle(_sizeRect.Left - 22, y, 20, 20);
            _gearRect = new Rectangle(_minRect.Left - 24, y, 20, 20);
            _pauseRect = new Rectangle(_gearRect.Left - 68, y - 1, 62, 22);
            using (var sz = new Pen(Theme.PanelMuted, 1.4f))
            {
                var b = Rectangle.Inflate(_sizeRect, -5, -5);
                if (_compact) { g.DrawRectangle(sz, b); }
                else { g.DrawRectangle(sz, b.Left + 2, b.Top, b.Width - 2, b.Height - 2); g.DrawRectangle(sz, b.Left, b.Top + 2, b.Width - 2, b.Height - 2); }
                var m = Rectangle.Inflate(_minRect, -5, -5);
                g.DrawLine(sz, m.Left, m.Bottom - 1, m.Right, m.Bottom - 1);
            }
            using (var gf = new Font("Segoe UI Symbol", 10.5f))
                TextRenderer.DrawText(g, "⚙", gf, _gearRect, _settings ? Theme.PanelAccent : Theme.PanelMuted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            if (UpdateText.StartsWith("Naya"))
            {
                using var nd = new SolidBrush(Theme.PanelAccent);
                g.FillEllipse(nd, _gearRect.Right - 6, _gearRect.Top + 1, 6, 6);
            }
            Pill(g, _pauseRect, paused ? "Resume" : "Pause", paused ? Theme.PanelAccent : Theme.PanelCard2);
            using var x = new Pen(Theme.PanelMuted, 1.6f);
            g.DrawLine(x, _closeRect.Left + 6, _closeRect.Top + 6, _closeRect.Right - 6, _closeRect.Bottom - 6);
            g.DrawLine(x, _closeRect.Right - 6, _closeRect.Top + 6, _closeRect.Left + 6, _closeRect.Bottom - 6);
        }
        y = HeaderH;
        GraphicsState? gState = null; // scroll bitmap tukde se hota hai

        // --- Ijazat ka sawaal: sabse upar, peela kinara, teen button.
        if (Permission.Pending is { } ask)
        {
            using var qFont = new Font("Segoe UI", 9.5f);
            var qSize = TextRenderer.MeasureText(g, ask.Question, qFont, new Size(inner - 24, 300), TextFormatFlags.WordBreak);
            var h = 30 + qSize.Height + 40;
            if (draw)
            {
                var rect = new Rectangle(Pad, y, inner, h);
                using var path = Theme.Rounded(rect, 10);
                using var fill = new SolidBrush(Color.FromArgb(0x2A, 0x22, 0x10));
                g.FillPath(fill, path);
                using var pen = new Pen(Theme.Warning, 1.4f);
                g.DrawPath(pen, path);
                using var lf = new Font("Segoe UI Semibold", 7.5f);
                TextRenderer.DrawText(g, $"IJAZAT CHAHIYE · {ask.Agent}", lf, new Point(rect.Left + 12, rect.Top + 8), Theme.Warning);
                TextRenderer.DrawText(g, ask.Question, qFont, new Rectangle(rect.Left + 12, rect.Top + 24, inner - 24, qSize.Height + 2),
                    Theme.PanelText, TextFormatFlags.WordBreak);
                var by = rect.Bottom - 34;
                _yesRect = new Rectangle(rect.Left + 12, by, 70, 24);
                _leaseRect = new Rectangle(_yesRect.Right + 8, by, 110, 24);
                _noRect = new Rectangle(_leaseRect.Right + 8, by, 60, 24);
                Pill(g, _yesRect, "Haan", Theme.PanelAccent);
                Pill(g, _leaseRect, "10 min tak haan", Theme.PanelCard2);
                Pill(g, _noRect, "Na", Theme.Danger);
            }
            y += h + 8;
        }
        else { _yesRect = _leaseRect = _noRect = Rectangle.Empty; }

        // --- Lease / read-only / agent: ek patli line
        if (draw)
        {
            using var small = new Font("Segoe UI", 8.5f);
            var ro = ReadOnlyState?.Invoke() ?? false;
            var x = Pad;
            var agentText = Activity.Agent.Length > 0 ? "Agent: " + Activity.Agent : "Agent: —";
            var pillW = ro ? 96 : 78;
            var agentW = Math.Min(TextRenderer.MeasureText(agentText, small).Width,
                Math.Max(40, W - Pad * 2 - pillW - 8));
            TextRenderer.DrawText(g, agentText, small, new Rectangle(x, y + 3, agentW, 16),
                Theme.PanelMuted, TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            x += agentW + 8;
            _readRect = new Rectangle(x, y, pillW, 22);
            Pill(g, _readRect, ro ? "Sirf-dekhna ✓" : "Sirf-dekhna", ro ? Theme.Warning : Theme.PanelCard2);
            if (Permission.LeaseActive)
            {
                var left = Permission.LeaseLeft;
                _revokeRect = new Rectangle(W - Pad - 120, y, 120, 22);
                Pill(g, _revokeRect, $"Lease {left.Minutes}:{left.Seconds:00} · Roko", Theme.Danger);
            }
            else _revokeRect = Rectangle.Empty;
        }
        y += 30;

        if (_settings) { _agentRects.Clear(); _taskRects.Clear(); return FinishMeasure(g, draw, gState, SettingsView(g, draw, y, inner)); }

        // Kai agent saath: har agent ka APNA hissa (naam, rang, lakshya, abhi,
        // aage, kis window me, lease, task list) + apna "Roko/Chalao" — malik
        // ek agent ko rok sake, baaki chalte rahein. Text wrap hota hai, kata
        // nahi (v0.6.4: pehle ek line me kat jata tha).
        var agents = Activity.ActiveAgents();
        _agentRects.Clear();
        _taskRects.Clear();
        var multi = agents.Count > 1;
        if (multi)
        {
            using var lf = new Font("Segoe UI Semibold", 7.5f);
            using var nf = new Font("Segoe UI Semibold", 9f);
            using var bf = new Font("Segoe UI", 8.5f);
            if (draw) TextRenderer.DrawText(g, $"AGENTS · {agents.Count} saath · har ek ka apna hissa", lf, new Point(Pad, y), Theme.PanelMuted);
            y += 18;
            var leases = WindowLeases.Snapshot();
            foreach (var a in agents)
            {
                var rows = new List<(string Label, string Text)>();
                if (a.Goal.Length > 0) rows.Add(("Lakshya", a.Goal));
                rows.Add(("Abhi", a.Paused ? "Malik ne roka — Chalao dabne tak ruka" : a.Doing.Length > 0 ? a.Doing : "—"));
                if (a.Target.Length > 0) rows.Add(("Kahaan", a.Target));
                if (a.Next.Length > 0 && !_compact) rows.Add(("Aage", a.Next));
                var lease = leases.FirstOrDefault(l => l.Agent.Equals(a.Name, StringComparison.OrdinalIgnoreCase));
                if (lease.Agent != null) rows.Add(("Lease", $"{lease.Label} ({lease.SecondsLeft}s)"));
                if (a.Route.Length > 0) rows.Add(("Raasta", a.Route == "direct" ? "seedha (Tailscale)" : "relay"));
                var textW = inner - 92;
                var rowH = rows.Select(r => Math.Max(17,
                    TextRenderer.MeasureText(g, r.Text, bf, new Size(textW, 300), TextFormatFlags.WordBreak).Height + 2)).ToList();
                var tasksH = TasksHeight(g, a, inner - 38);
                var h = 30 + rowH.Sum() + tasksH + 6;
                var rect = new Rectangle(Pad, y, inner, h);
                var btn = new Rectangle(rect.Right - 12 - 64, rect.Top + 6, 64, 22);
                _agentRects.Add((btn, a.Name));
                if (draw)
                {
                    var col = Theme.AgentColor(a.Name);
                    using var path = Theme.Rounded(rect, 14);
                    // Card me agent ke rang ki jhalak + upar roshni (sheesha).
                    using (var grad = new LinearGradientBrush(rect,
                        Theme.Blend(Theme.PanelCard, col, 0.30f),
                        Theme.Blend(Theme.PanelCard, col, 0.10f), 90f))
                        g.FillPath(grad, path);
                    using (var pen = new Pen(Color.FromArgb(190, col), 1.4f)) g.DrawPath(pen, path);
                    using (var bar = new SolidBrush(col))
                    {
                        using var bp = Theme.Rounded(new Rectangle(rect.Left + 5, rect.Top + 10, 5, rect.Height - 20), 2);
                        g.FillPath(bar, bp);
                    }
                    using (var ring = new Pen(col, 1.6f)) g.DrawEllipse(ring, rect.Left + 15, rect.Top + 9, 11, 11);
                    using (var dot = new SolidBrush(col)) g.FillEllipse(dot, rect.Left + 18, rect.Top + 12, 5, 5);
                    using var nameF = new Font("Segoe UI Semibold", 10.5f);
                    TextRenderer.DrawText(g, a.Name, nameF, new Rectangle(rect.Left + 32, rect.Top + 5, inner - 126, 20), col,
                        TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
                    Pill(g, btn, a.Paused ? "Chalao" : "Roko", a.Paused ? Theme.PanelAccent : col);
                    var ry = rect.Top + 28;
                    for (var i = 0; i < rows.Count; i++)
                    {
                        TextRenderer.DrawText(g, rows[i].Label, lf, new Point(rect.Left + 32, ry + 2), Theme.PanelMuted);
                        TextRenderer.DrawText(g, rows[i].Text, bf, new Rectangle(rect.Left + 86, ry, textW - 6, rowH[i]),
                            rows[i].Label == "Abhi" && a.Paused ? Theme.Warning : Theme.PanelText,
                            TextFormatFlags.WordBreak);
                        ry += rowH[i];
                    }
                    DrawTasks(g, a, rect.Left + 32, ry, inner - 44);
                }
                else if (a.Tasks.Count > 0)
                {
                    _taskRects.Add((new Rectangle(Pad + 32, y + 30 + rowH.Sum(), inner - 44, 20), a.Name));
                }
                y += h + 6;
            }
            y += 2;
        }

        if (_compact && !multi)
        {
            var line = Activity.Doing.Length > 0 ? Activity.Doing : working ? "Command chal raha hai…" : "Taiyaar";
            y = Section(g, draw, y, inner, "ABHI", line, Theme.PanelText, Theme.PanelAccent);
            return FinishMeasure(g, draw, gState, y + 4);
        }

        if (!multi)
        {
            if (Activity.Goal.Length > 0)
                y = Section(g, draw, y, inner, "LAKSHYA", Activity.Goal, Theme.PanelText, null);

            // Abhi — sabse bada card, neela kinara
            var doing = Activity.Doing.Length > 0 ? Activity.Doing
                : working ? "Command chal raha hai…" : "Kuch nahi — agent ke agle kadam ka intezaar";
            y = Section(g, draw, y, inner, "ABHI KYA KAR RAHA HAI", doing, Theme.PanelText, Theme.PanelAccent);

            // Ek agent ho tab bhi uski task list dikhe.
            var me = agents.FirstOrDefault(a => a.Name.Equals(Activity.Agent, StringComparison.OrdinalIgnoreCase))
                     ?? agents.FirstOrDefault();
            if (me is { Tasks.Count: > 0 })
            {
                var th = TasksHeight(g, me, inner - 24) + 12;
                if (draw)
                {
                    var rect = new Rectangle(Pad, y, inner, th);
                    var col = Theme.AgentColor(me.Name);
                    using var path = Theme.Rounded(rect, 14);
                    using (var grad = new LinearGradientBrush(rect,
                        Theme.Blend(Theme.PanelCard, col, 0.26f),
                        Theme.Blend(Theme.PanelCard, col, 0.08f), 90f))
                        g.FillPath(grad, path);
                    using (var pen = new Pen(Color.FromArgb(190, col), 1.4f)) g.DrawPath(pen, path);
                    using var bar = new SolidBrush(col);
                    using (var bp = Theme.Rounded(new Rectangle(rect.Left + 5, rect.Top + 10, 5, rect.Height - 20), 2))
                        g.FillPath(bar, bp);
                    DrawTasks(g, me, rect.Left + 18, rect.Top + 6, inner - 30);
                }
                else
                {
                    _taskRects.Add((new Rectangle(Pad + 12, y + 6, inner - 24, 20), me.Name));
                }
                y += th + 8;
            }

            // Kahaan + kya istemal
            var where = Activity.TargetApp.Length > 0 ? Activity.TargetApp : "—";
            var kind = Activity.TargetKind switch
            {
                "browser" => "Browser",
                "terminal" => "Terminal",
                "files" => "Files",
                "shell" => "PowerShell (chhupa)",
                "app" => "App",
                _ => "",
            };
            var whereLine = kind.Length > 0 ? $"{kind}: {where}" : where;
            if (Activity.Using.Length > 0) whereLine += $"\nIstemal: {Activity.Using}";
            y = Section(g, draw, y, inner, "KAHAAN · KYA ISTEMAL", whereLine, Theme.PanelText, null);

            if (Activity.NotDoing.Length > 0)
                y = Section(g, draw, y, inner, "KYA NAHI KAR RAHA", Activity.NotDoing, Theme.Warning, null);

            if (Activity.Next.Length > 0)
                y = Section(g, draw, y, inner, "AAGE KI SOCH", Activity.Next, Theme.PanelMuted, null);
        }

        // Tools — chhoti suchi
        var all = Activity.RecentTools();
        var multiTools = multi;
        var tools = all.Skip(Math.Max(0, all.Count - ToolRows)).ToList();
        _jumpRect = Rectangle.Empty;
        if (tools.Count > 0)
        {
            _toolsRect = new Rectangle(0, y, W, 18 + tools.Count * 19);
            if (draw && all.Count > ToolRows)
            {
                using var tf = new Font("Segoe UI", 7.5f);
                TextRenderer.DrawText(g, $"{all.Count} me se · panel wheel se scroll", tf,
                    new Point(Pad + 44, y), Theme.PanelMuted);
            }
            if (draw)
            {
                using var label = new Font("Segoe UI Semibold", 7.5f);
                TextRenderer.DrawText(g, "TOOLS", label, new Point(Pad, y), Theme.PanelMuted);
            }
            y += 18;
            using var mono = new Font("Consolas", 8.5f);
            using var small = new Font("Segoe UI", 8.5f);
            foreach (var t in tools)
            {
                if (draw)
                {
                    using var dot = new SolidBrush(t.Ok ? Theme.Success : Theme.Danger);
                    g.FillEllipse(dot, Pad + 1, y + 5, 6, 6);
                    TextRenderer.DrawText(g, t.Cmd, mono, new Point(Pad + 12, y), Theme.PanelAccent);
                    var cw = TextRenderer.MeasureText(t.Cmd, mono).Width;
                    var ms = t.Ms >= 1000 ? $"{t.Ms / 1000.0:0.0}s" : $"{t.Ms}ms";
                    var msW = TextRenderer.MeasureText(ms, small).Width;
                    var detail = multiTools && t.Agent.Length > 0 ? $"{t.Agent}: {t.Detail}" : t.Detail;
                    TextRenderer.DrawText(g, detail, small,
                        new Rectangle(Pad + 12 + cw, y, inner - 16 - cw - msW, 16), Theme.PanelMuted,
                        TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
                    TextRenderer.DrawText(g, ms, small, new Point(W - Pad - msW, y), Theme.PanelMuted);
                }
                y += 19;
            }
            y += 4;
        }

        if (draw)
        {
            using var tiny = new Font("Segoe UI", 7.5f);
            TextRenderer.DrawText(g, $"v{Program.Version} · Ctrl+Alt+P = sab turant Pause (full screen me bhi)",
                tiny, new Point(Pad, y + 5), Theme.PanelMuted);
        }
        _updateRect = Rectangle.Empty;
        y += 28;
        return FinishMeasure(g, draw, gState, y + 6);
    }

    // Body scroll ka hisaab band karo: clip/translate wapas, click wale
    // hisse screen ke naap par (scroll ghata kar), scrollbar + sthir grip.
    private int FinishMeasure(Graphics g, bool draw, GraphicsState? state, int contentBottom)
    {
        _ = state;
        var contentH = Math.Max(0, contentBottom - HeaderH);
        if (_scrollY != 0)
        {
            Rectangle Shift(Rectangle r) => r.IsEmpty ? r : new Rectangle(r.X, r.Y - _scrollY, r.Width, r.Height);
            _yesRect = Shift(_yesRect); _leaseRect = Shift(_leaseRect); _noRect = Shift(_noRect);
            _revokeRect = Shift(_revokeRect); _readRect = Shift(_readRect);
            _updateRect = Shift(_updateRect); _folderRect = Shift(_folderRect);
            _logRect = Shift(_logRect); _unblockRect = Shift(_unblockRect);
            _jumpRect = Shift(_jumpRect); _toolsRect = Shift(_toolsRect);
            for (var i = 0; i < _agentRects.Count; i++) _agentRects[i] = (Shift(_agentRects[i].Rect), _agentRects[i].Agent);
            for (var i = 0; i < _taskRects.Count; i++) _taskRects[i] = (Shift(_taskRects[i].Rect), _taskRects[i].Agent);
        }
        return contentH;
    }

    private void DrawGrip(Graphics g, int y)
    {
        _gripRect = new Rectangle(W - 18, y + 10, 16, 16);
        using var p = new Pen(Theme.Offline, 1.3f);
        for (var i = 0; i < 3; i++)
            g.DrawLine(p, _gripRect.Right - 3 - i * 4, _gripRect.Bottom - 3, _gripRect.Right - 3, _gripRect.Bottom - 3 - i * 4);
    }

    // Settings: zaroori cheezein ek jagah — update, sirf-dekhna, folder, log,
    // band kiye agent, shortcut. Seedha bahar Update button ab nahi.
    private int SettingsView(Graphics g, bool draw, int y, int inner)
    {
        using var lf = new Font("Segoe UI Semibold", 7.5f);
        using var bf = new Font("Segoe UI", 9f);
        void Row(string label, string value, ref Rectangle btn, string btnText, Color fill)
        {
            // Text poora dikhe, kate nahi: button ki chaudai pehle naapo,
            // bachi jagah me value wrap ho, card lambai usi hisaab se.
            var bw = TextRenderer.MeasureText(btnText, bf).Width + 24;
            var valueW = Math.Max(80, inner - 24 - bw - 10);
            var vh = TextRenderer.MeasureText(g, value, bf, new Size(valueW, 300),
                TextFormatFlags.WordBreak).Height;
            var cardH = Math.Max(48, 30 + vh);
            if (draw)
            {
                var rect = new Rectangle(Pad, y, inner, cardH);
                using var path = Theme.Rounded(rect, 14);
                using (var grad = new LinearGradientBrush(rect,
                    Theme.Blend(Theme.PanelCard, Theme.PanelHi, 0.16f), Theme.PanelCard, 90f))
                    g.FillPath(grad, path);
                using (var pen = new Pen(Theme.PanelBorder)) g.DrawPath(pen, path);
                TextRenderer.DrawText(g, label, lf, new Point(rect.Left + 12, rect.Top + 7), Theme.PanelMuted);
                TextRenderer.DrawText(g, value, bf, new Rectangle(rect.Left + 12, rect.Top + 22, valueW, vh + 2),
                    Theme.PanelText, TextFormatFlags.WordBreak);
                btn = new Rectangle(rect.Right - 12 - bw, rect.Top + (cardH - 24) / 2, bw, 24);
                Pill(g, btn, btnText, fill);
            }
            else
            {
                btn = new Rectangle(Pad + inner - 12 - bw, y + (cardH - 24) / 2, bw, 24);
            }
            y += cardH + 8;
        }
        var up = UpdateText.Length > 0 ? UpdateText : $"v{Program.Version} chal raha hai";
        Row("UPDATE", up, ref _updateRect, UpdateText.StartsWith("Naya") ? "Update karo" : "Update dekho",
            UpdateText.StartsWith("Naya") ? Theme.PanelAccent : Theme.PanelCard2);
        var ro = ReadOnlyState?.Invoke() ?? false;
        var dummy = Rectangle.Empty;
        Row("CONTROL", ro ? "Sirf-dekhna chalu: agent dekh sakta hai, chhoo nahi sakta" : "Agent dekh aur chala sakta hai (ijazat se)",
            ref dummy, ro ? "Control kholo" : "Sirf-dekhna", ro ? Theme.Warning : Theme.PanelCard2);
        if (draw) _readRect = dummy;
        Row("FILES", "Downloads\\HarkDesktop — agent sirf yahin rakhta/leta hai", ref _folderRect, "Folder kholo", Theme.PanelCard2);
        Row("LOG", "Kya hua, kab hua — saaf record", ref _logRect, "Log kholo", Theme.PanelCard2);
        var blocked = BlockedList?.Invoke() ?? new List<string>();
        Row("BAND KIYE AGENT", blocked.Count == 0 ? "Koi nahi" : string.Join(", ", blocked), ref _unblockRect,
            "Sab kholo", blocked.Count == 0 ? Theme.PanelCard : Theme.PanelCard2);
        if (blocked.Count == 0) _unblockRect = Rectangle.Empty;
        if (draw)
        {
            using var tf = new Font("Segoe UI", 8f);
            TextRenderer.DrawText(g, "Ctrl+Alt+P turant Pause · × band karne par bhi kaam background me chalta hai · H button se panel wapas",
                tf, new Rectangle(Pad, y, inner, 34), Theme.PanelMuted, TextFormatFlags.WordBreak);
        }
        return y + 52;
    }

    private static void Pill(Graphics g, Rectangle r, string text, Color fill)
    {
        using var path = Theme.Rounded(r, r.Height / 2);
        using (var grad = new LinearGradientBrush(r,
            Theme.Blend(fill, Color.White, 0.28f), fill, 90f))
            g.FillPath(grad, path);
        using (var pen = new Pen(Color.FromArgb(90, Color.White))) g.DrawPath(pen, path);
        using var f = new Font("Segoe UI Semibold", 8.5f);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var tb = new SolidBrush(Theme.OnFill(fill));
        g.DrawString(text, f, tb, r, sf);
    }

    // Task list ki lambai: header (▸/▾ TASK · x/y ho gaye · z bache) +
    // khuli ho to har task wrap ke saath. Band ho to sirf header.
    private int TasksHeight(Graphics g, Agents.State a, int width)
    {
        if (a.Tasks.Count == 0) return 0;
        var h = 22;
        if (_tasksClosed.Contains(a.Name)) return h;
        using var bf = new Font("Segoe UI", 8.5f);
        foreach (var t in a.Tasks)
            h += Math.Max(18, TextRenderer.MeasureText(g, t.Text, bf,
                new Size(width - 24, 300), TextFormatFlags.WordBreak).Height + 3);
        return h + 2;
    }

    // Task list rangna: ho gaya = ✓ + kata hua halka text, bacha = ○.
    // Header par click = chhota-bada (expand/collapse), rect _taskRects me.
    private void DrawTasks(Graphics g, Agents.State a, int x, int y, int width)
    {
        if (a.Tasks.Count == 0) return;
        var done = a.Tasks.Count(t => t.Done);
        var open = !_tasksClosed.Contains(a.Name);
        _taskRects.Add((new Rectangle(x, y, width, 20), a.Name));
        using var hf = new Font("Segoe UI Semibold", 8f);
        var head = $"{(open ? "▾" : "▸")} TASK · {done}/{a.Tasks.Count} ho gaye"
                   + (done < a.Tasks.Count ? $" · {a.Tasks.Count - done} bache" : " · sab ho gaya ✓");
        TextRenderer.DrawText(g, head, hf, new Point(x, y + 2),
            done == a.Tasks.Count ? Theme.Success : Theme.PanelAccent);
        if (!open) return;
        using var bf = new Font("Segoe UI", 8.5f);
        var ty = y + 22;
        foreach (var t in a.Tasks)
        {
            var th = Math.Max(18, TextRenderer.MeasureText(g, t.Text, bf,
                new Size(width - 24, 300), TextFormatFlags.WordBreak).Height + 3);
            TextRenderer.DrawText(g, t.Done ? "✓" : "○", bf, new Point(x + 2, ty),
                t.Done ? Theme.Success : Theme.PanelMuted);
            TextRenderer.DrawText(g, t.Text, bf, new Rectangle(x + 22, ty, width - 24, th),
                t.Done ? Theme.PanelMuted : Theme.PanelText, TextFormatFlags.WordBreak);
            if (t.Done)
            {
                // Kata hua: text ki pehli line ke beech se halki line.
                using var pen = new Pen(Color.FromArgb(140, Theme.PanelMuted), 1f);
                var tw = Math.Min(width - 24,
                    TextRenderer.MeasureText(g, t.Text, bf, new Size(width - 24, 300),
                        TextFormatFlags.WordBreak).Width);
                g.DrawLine(pen, x + 22, ty + 8, x + 22 + tw, ty + 8);
            }
            ty += th;
        }
    }

    private static int Section(Graphics g, bool draw, int y, int inner, string label,
        string body, Color color, Color? accent)
    {
        using var labelFont = new Font("Segoe UI Semibold", 7.5f);
        using var bodyFont = new Font("Segoe UI", 9.5f);
        var textW = inner - 24;
        var size = TextRenderer.MeasureText(g, body, bodyFont, new Size(textW, 400),
            TextFormatFlags.WordBreak);
        var cardH = 28 + size.Height;
        if (draw)
        {
            var rect = new Rectangle(Pad, y, inner, cardH);
            using var path = Theme.Rounded(rect, 14);
            var top = accent is Color ac ? Theme.Blend(Theme.PanelCard, ac, 0.22f) : Theme.Blend(Theme.PanelCard, Theme.PanelHi, 0.12f);
            using (var grad = new LinearGradientBrush(rect, top, Theme.PanelCard, 90f))
                g.FillPath(grad, path);
            using (var pen = new Pen(accent is Color a2 ? Color.FromArgb(190, a2) : Theme.PanelBorder, 1.2f))
                g.DrawPath(pen, path);
            if (accent is Color a)
            {
                using var bar = new SolidBrush(a);
                using var bp = Theme.Rounded(new Rectangle(rect.Left + 5, rect.Top + 10, 5, rect.Height - 20), 2);
                g.FillPath(bar, bp);
            }
            TextRenderer.DrawText(g, label, labelFont, new Point(rect.Left + 18, rect.Top + 7),
                accent ?? Theme.PanelMuted);
            TextRenderer.DrawText(g, body, bodyFont,
                new Rectangle(rect.Left + 18, rect.Top + 22, textW - 6, size.Height + 2),
                color, TextFormatFlags.WordBreak);
        }
        return y + cardH + 8;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        if (_pauseRect.Contains(e.Location)) { _togglePause(); _dirty = true; return; }
        foreach (var (rect, agent) in _agentRects)
            if (rect.Contains(e.Location)) { Agents.TogglePaused(agent); _dirty = true; Invalidate(); return; }
        foreach (var (rect, agent) in _taskRects)
            if (rect.Contains(e.Location))
            {
                if (!_tasksClosed.Remove(agent)) _tasksClosed.Add(agent);
                Relayout();
                return;
            }
        if (_yesRect.Contains(e.Location)) { Permission.Answer(1); return; }
        if (_leaseRect.Contains(e.Location)) { Permission.Answer(2); return; }
        if (_noRect.Contains(e.Location)) { Permission.Answer(0); return; }
        if (_revokeRect.Contains(e.Location)) { Permission.Revoke(); return; }
        if (_readRect.Contains(e.Location)) { ToggleReadOnly?.Invoke(); _dirty = true; return; }
        if (_updateRect.Contains(e.Location)) { UpdateClicked?.Invoke(); return; }
        if (_gearRect.Contains(e.Location)) { _settings = !_settings; Relayout(); return; }
        if (_minRect.Contains(e.Location)) { Hide(); Minimized?.Invoke(); return; }
        if (_jumpRect.Contains(e.Location)) { _toolScroll = 0; Invalidate(); return; }
        if (_folderRect.Contains(e.Location) && _settings) { OpenFolder?.Invoke(); return; }
        if (_logRect.Contains(e.Location) && _settings) { OpenLog?.Invoke(); return; }
        if (_unblockRect.Contains(e.Location) && _settings) { UnblockAll?.Invoke(); Relayout(); return; }
        var edge = EdgeAt(e.Location);
        if (edge.Length > 0)
        {
            _resizing = true; _resizeEdge = edge;
            _resizeStart = Bounds; _resizeMouse = Cursor.Position;
            return;
        }
        if (_sizeRect.Contains(e.Location))
        {
            _compact = !_compact;
            W = _compact ? 300 : Math.Max(W, 360);
            Width = W;
            Relayout();
            return;
        }
        if (_closeRect.Contains(e.Location)) { Hide(); Closed?.Invoke(); return; }
        _dragging = true;
        _dragFrom = e.Location;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hot = new[] { _pauseRect, _closeRect, _sizeRect, _yesRect, _leaseRect, _noRect, _revokeRect, _readRect,
            _updateRect, _minRect, _gearRect, _jumpRect, _folderRect, _logRect, _unblockRect };
        var edgeNow = _resizing ? _resizeEdge : EdgeAt(e.Location);
        Cursor = edgeNow is "bl" or "br" ? Cursors.SizeNWSE
            : edgeNow is "l" or "r" ? Cursors.SizeWE
            : edgeNow == "b" ? Cursors.SizeNS
            : hot.Any(r => r.Contains(e.Location)) || _agentRects.Any(a => a.Rect.Contains(e.Location)) || _taskRects.Any(a => a.Rect.Contains(e.Location)) ? Cursors.Hand : Cursors.Default;
        if (_resizing)
        {
            // Screen ke naap se: panel ke andar ke e.X se chaudaai sirf badhti
            // thi, ghatti nahi (malik ki shikayat) — delta screen se lo.
            var dx = Cursor.Position.X - _resizeMouse.X;
            var dy = Cursor.Position.Y - _resizeMouse.Y;
            var left = _resizeStart.Left; var width = _resizeStart.Width;
            if (_resizeEdge.Contains('r')) width = Math.Clamp(_resizeStart.Width + dx, 280, 620);
            if (_resizeEdge.Contains('l'))
            {
                width = Math.Clamp(_resizeStart.Width - dx, 280, 620);
                left = _resizeStart.Right - width;
            }
            W = width; Left = left; Width = width;
            if (_resizeEdge.Contains('b'))
            {
                _userH = Math.Clamp(_resizeStart.Height + dy, 220, 1000);
                Height = _userH.Value;
            }
            Relayout();
            return;
        }
        if (!_dragging) return;
        // Ghaseetne me aadhe se zyada screen ke bahar nahi jaata.
        var want = new Point(Left + e.X - _dragFrom.X, Top + e.Y - _dragFrom.Y);
        var vs = SystemInformation.VirtualScreen;
        Location = new Point(Math.Clamp(want.X, vs.Left - Width / 2, vs.Right - Width / 2),
            Math.Clamp(want.Y, vs.Top, vs.Bottom - Math.Min(Height / 2, 120)));
    }

    // Kinara: daayein/baayein/neeche 8px + kone. Upar header ghaseetne ke liye.
    private string EdgeAt(Point p)
    {
        const int m = 8;
        var l = p.X <= m; var r = p.X >= Width - m; var b = p.Y >= Height - m;
        if (_gripRect.Contains(p)) return "br";
        if (b && l) return "bl";
        if (b && r) return "br";
        if (b) return "b";
        if (l) return "l";
        if (r) return "r";
        return "";
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (EdgeAt(e.Location).Length == 0) return;
        _userH = null; W = 360; Width = W; Relayout(); // auto aakaar wapas
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_resizing) { _resizing = false; _resizeEdge = ""; Moved?.Invoke(Location); return; }
        if (!_dragging) return;
        _dragging = false;
        SnapIntoView();
    }

    // Selftest ke liye bhi khule.
    public bool SettingsOpen { get => _settings; set { _settings = value; Relayout(); } }
    public int ToolScroll { get => _toolScroll; set { _toolScroll = value; _scrollY = value * 56; Relayout(); } }
    public bool Snapping => _snap.Enabled;

    public void SnapIntoView()
    {
        // Jis screen par hai uske kaam-kshetra me poora aa jaaye — narmi se.
        var wa = Screen.FromPoint(new Point(Left + Width / 2, Top + 20)).WorkingArea;
        var to = new Point(Math.Clamp(Left, wa.Left + 4, Math.Max(wa.Left + 4, wa.Right - Width - 4)),
            Math.Clamp(Top, wa.Top + 4, Math.Max(wa.Top + 4, wa.Bottom - Height - 4)));
        if (to == Location) { Moved?.Invoke(Location); return; }
        _snapFrom = Location; _snapTo = to; _snapStart = DateTime.Now;
        _snap.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _coalesce.Dispose(); _spin.Dispose(); _snap.Dispose(); }
        base.Dispose(disposing);
    }
}
