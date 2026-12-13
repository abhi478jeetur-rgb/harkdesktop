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
    public sealed record ToolUse(DateTime At, string Cmd, string Detail, long Ms, bool Ok);

    private static readonly object Gate = new();
    private static readonly LinkedList<ToolUse> Tools = new();
    private const int MaxTools = 12;

    public static string Doing { get; private set; } = "";
    public static string NotDoing { get; private set; } = "";
    public static string Next { get; private set; } = "";
    public static string Goal { get; private set; } = "";
    public static string Using { get; private set; } = "";      // agent ki apni baat: "Chrome + Muse extension"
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
        Changed?.Invoke();
    }

    public static void AddTool(string cmd, string detail, long ms, bool ok)
    {
        lock (Gate)
        {
            Tools.AddFirst(new ToolUse(DateTime.Now, cmd, Clip(detail, 70), ms, ok));
            while (Tools.Count > MaxTools) Tools.RemoveLast();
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
    private const int W = 360;
    private const int Pad = 16;
    private readonly System.Windows.Forms.Timer _coalesce = new() { Interval = 250 };
    private readonly System.Windows.Forms.Timer _spin = new() { Interval = 60 };
    private readonly Func<bool> _working;
    private readonly Func<bool> _paused;
    private readonly Action _togglePause;
    private bool _dirty;
    private float _spinAngle;
    private Rectangle _pauseRect, _closeRect;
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
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Bg;
        DoubleBuffered = true;
        Size = new Size(W, 420);
        Text = "HarkDesktop — Live";
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        Activity.Changed += () => { _dirty = true; };
        _coalesce.Tick += (_, _) =>
        {
            if (!_dirty || !Visible) return;
            _dirty = false;
            Relayout();
        };
        _coalesce.Start();
        _spin.Tick += (_, _) =>
        {
            if (!Visible) return;
            _spinAngle = (_spinAngle + 18) % 360;
            Invalidate(new Rectangle(Pad - 2, Pad - 2, 24, 24));
        };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x00000080; // NOACTIVATE | TOOLWINDOW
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

    // Lambai saamagri ke hisaab se.
    private void Relayout()
    {
        using var g = CreateGraphics();
        var h = Measure(g, draw: false);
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
        e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        Measure(e.Graphics, draw: true);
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
            g.Clear(Theme.Bg);
            using var border = new Pen(Theme.Border);
            g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
            var dotColor = Theme.StateColor("paired", paused, working);
            if (working && !paused)
            {
                using var track = new Pen(Color.FromArgb(60, Theme.AccentBright), 2.5f);
                using var arc = new Pen(Theme.AccentBright, 2.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawEllipse(track, Pad, y + 1, 18, 18);
                g.DrawArc(arc, Pad, y + 1, 18, 18, _spinAngle, 100);
            }
            else
            {
                using var dot = new SolidBrush(dotColor);
                g.FillEllipse(dot, Pad + 4, y + 5, 10, 10);
            }
            using var title = new Font("Segoe UI Semibold", 11.5f);
            TextRenderer.DrawText(g, "Hark Live", title, new Point(Pad + 26, y - 1), Theme.Text);
            var sub = paused ? "Pause chalu" : working ? "kaam chal raha hai" : "taiyaar";
            using var small = new Font("Segoe UI", 8.5f);
            var titleW = TextRenderer.MeasureText("Hark Live", title).Width;
            TextRenderer.DrawText(g, "· " + sub, small, new Point(Pad + 26 + titleW, y + 2),
                paused ? Theme.Danger : working ? Theme.AccentBright : Theme.Muted);

            _closeRect = new Rectangle(W - Pad - 20, y, 20, 20);
            _pauseRect = new Rectangle(_closeRect.Left - 70, y - 1, 64, 22);
            using (var path = Theme.Rounded(_pauseRect, 11))
            using (var fill = new SolidBrush(paused ? Theme.Accent : Theme.Surface2))
                g.FillPath(fill, path);
            TextRenderer.DrawText(g, paused ? "Resume" : "Pause", small, _pauseRect,
                Theme.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            using var x = new Pen(Theme.Muted, 1.6f);
            g.DrawLine(x, _closeRect.Left + 6, _closeRect.Top + 6, _closeRect.Right - 6, _closeRect.Bottom - 6);
            g.DrawLine(x, _closeRect.Right - 6, _closeRect.Top + 6, _closeRect.Left + 6, _closeRect.Bottom - 6);
        }
        y += 34;

        if (Activity.Goal.Length > 0)
            y = Section(g, draw, y, inner, "LAKSHYA", Activity.Goal, Theme.Text, null);

        // Abhi — sabse bada card, neela kinara
        var doing = Activity.Doing.Length > 0 ? Activity.Doing
            : working ? "Command chal raha hai…" : "Kuch nahi — agent ke agle kadam ka intezaar";
        y = Section(g, draw, y, inner, "ABHI KYA KAR RAHA HAI", doing, Theme.Text, Theme.Accent);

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
        y = Section(g, draw, y, inner, "KAHAAN · KYA ISTEMAL", whereLine, Theme.Text, null);

        if (Activity.NotDoing.Length > 0)
            y = Section(g, draw, y, inner, "KYA NAHI KAR RAHA", Activity.NotDoing, Theme.Warning, null);

        if (Activity.Next.Length > 0)
            y = Section(g, draw, y, inner, "AAGE KI SOCH", Activity.Next, Theme.Muted, null);

        // Tools — chhoti suchi
        var tools = Activity.RecentTools().Take(5).ToList();
        if (tools.Count > 0)
        {
            if (draw)
            {
                using var label = new Font("Segoe UI Semibold", 7.5f);
                TextRenderer.DrawText(g, "TOOLS", label, new Point(Pad, y), Theme.Muted);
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
                    TextRenderer.DrawText(g, t.Cmd, mono, new Point(Pad + 12, y), Theme.AccentBright);
                    var cw = TextRenderer.MeasureText(t.Cmd, mono).Width;
                    var ms = t.Ms >= 1000 ? $"{t.Ms / 1000.0:0.0}s" : $"{t.Ms}ms";
                    var msW = TextRenderer.MeasureText(ms, small).Width;
                    TextRenderer.DrawText(g, t.Detail, small,
                        new Rectangle(Pad + 12 + cw, y, inner - 16 - cw - msW, 16), Theme.Muted,
                        TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
                    TextRenderer.DrawText(g, ms, small, new Point(W - Pad - msW, y), Theme.Muted);
                }
                y += 19;
            }
            y += 4;
        }

        if (draw)
        {
            using var tiny = new Font("Segoe UI", 7.5f);
            TextRenderer.DrawText(g, "Ctrl+Alt+P = turant Pause  ·  ghaseet kar jagah badlo",
                tiny, new Point(Pad, y + 2), Color.FromArgb(0x5C, 0x67, 0x7D));
        }
        y += 24;
        return y + 6;
    }

    private static int Section(Graphics g, bool draw, int y, int inner, string label,
        string body, Color color, Color? accent)
    {
        using var labelFont = new Font("Segoe UI Semibold", 7.5f);
        using var bodyFont = new Font("Segoe UI", 9.5f);
        var textW = inner - 24;
        var size = TextRenderer.MeasureText(g, body, bodyFont, new Size(textW, 400),
            TextFormatFlags.WordBreak);
        var cardH = 28 + Math.Min(size.Height, 120);
        if (draw)
        {
            var rect = new Rectangle(Pad, y, inner, cardH);
            using var path = Theme.Rounded(rect, 10);
            using var fill = new SolidBrush(Theme.Surface);
            g.FillPath(fill, path);
            if (accent is Color a)
            {
                using var pen = new Pen(Color.FromArgb(150, a), 1.2f);
                g.DrawPath(pen, path);
                using var bar = new SolidBrush(a);
                g.FillRectangle(bar, rect.Left, rect.Top + 10, 3, rect.Height - 20);
            }
            TextRenderer.DrawText(g, label, labelFont, new Point(rect.Left + 12, rect.Top + 7), Theme.Muted);
            TextRenderer.DrawText(g, body, bodyFont,
                new Rectangle(rect.Left + 12, rect.Top + 22, textW, Math.Min(size.Height, 120) + 2),
                color, TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
        }
        return y + cardH + 8;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        if (_pauseRect.Contains(e.Location)) { _togglePause(); _dirty = true; return; }
        if (_closeRect.Contains(e.Location)) { Hide(); return; }
        _dragging = true;
        _dragFrom = e.Location;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = _pauseRect.Contains(e.Location) || _closeRect.Contains(e.Location)
            ? Cursors.Hand : Cursors.Default;
        if (!_dragging) return;
        Location = new Point(Left + e.X - _dragFrom.X, Top + e.Y - _dragFrom.Y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragging) { _dragging = false; Moved?.Invoke(Location); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _coalesce.Dispose(); _spin.Dispose(); }
        base.Dispose(disposing);
    }
}
