using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace HarkDesktop;

// ---------------------------------------------------------------------------
// Kai agent saamne: malik ko har pal pata rahe kaun kahaan hai, aur haath
// hamesha malik ka.
//  - AgentBadge: jis khidki par agent kaam kar raha hai, uske upar wale kinare
//    par chhoti goli "● Naam · kaam" — sirf jaankari, click-through.
//  - StopButton: khidki ke upar gol sheesha button, dhadakti laal ring.
//    Rukna SIRF isse hota hai (malik ka faisla): malik kahin aur click
//    kare ya tab hilaaye to agent ka control/kinara nahi hatta.
//  - CursorHint: malik ka cursor us khidki par jaaye to cursor ke paas
//    "Naam yahan kaam kar raha hai — rokna ho to gol Stop button dabayein".
//  - FullscreenPill: saamne full-screen khidki ho to bhi upar beech me
//    "Hark: N agent · Sab roko" — panel chhip jaye tab bhi rasta rahe.
// Sab layered, NOACTIVATE: kabhi focus nahi chheente.
// ---------------------------------------------------------------------------
public abstract class PillForm : LayeredForm
{
    protected PillForm(bool clickThrough) : base(clickThrough) { }

    protected void DrawPill(string text, Color dot, Color fill, Color textColor, float fontSize = 8.5f)
    {
        using var font = new Font("Segoe UI Semibold", fontSize);
        var size = TextRenderer.MeasureText(text, font);
        var w = size.Width + 34;
        var h = Math.Max(24, size.Height + 8);
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            using var path = Theme.Rounded(new Rectangle(0, 0, w - 1, h - 1), (h - 1) / 2);
            using (var b = new SolidBrush(fill)) g.FillPath(b, path);
            using (var pen = new Pen(Color.FromArgb(160, dot), 1.4f)) g.DrawPath(pen, path);
            using (var d = new SolidBrush(dot)) g.FillEllipse(d, 10, h / 2 - 4, 8, 8);
            using var tb = new SolidBrush(textColor);
            g.DrawString(text, font, tb, 22, (h - size.Height) / 2f + 1);
        }
        Size = new Size(w, h);
        Render(bmp);
    }
}

// v0.6.6: one place that applies the owner's overlay rule (OverlayRules)
// to an agent's badge, border and Stop button. TrayApp and the selftest
// both call this, so the selftest checks the real code path.
public static class AgentOverlaySet
{
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);

    public static bool IsFront(IntPtr h)
    {
        var fg = Native.GetForegroundWindow();
        return fg != IntPtr.Zero && h != IntPtr.Zero && (fg == h || GetAncestor(fg, 2) == h);
    }

    public static void Apply(string agent, IntPtr h, Rectangle r, bool paused, string doing, bool front,
        AgentBadge badge, WindowGlow glow, StopButton stop)
    {
        var (border, showStop, showBadge) = OverlayRules.For(front, paused);
        if (showBadge) badge.Place(r, paused, doing); else if (badge.Visible) badge.Hide();
        if (border) glow.Track(h, $"{agent} kaam kar raha hai", Theme.AgentColor(agent)); else glow.Stop();
        if (showStop) stop.Place(r, paused); else stop.HideButton();
    }
}

public sealed class AgentBadge : PillForm
{
    public string Agent { get; }
    private string _last = "";

    public AgentBadge(string agent) : base(clickThrough: true)
    {
        Agent = agent;
    }

    // Khidki ke upar wale kinare ke beech me (screen ke upar ho to andar).
    public void Place(Rectangle window, bool paused, string doing)
    {
        var text = paused ? $"{Agent} ruka hai" : $"{Agent} · {Short(doing)}";
        if (text != _last || !Visible)
        {
            _last = text;
            if (!Visible) ShowNoActivate();
            DrawPill(text, Theme.AgentColor(Agent), paused ? Color.FromArgb(235, 0x51, 0x3A, 0x20) : Color.FromArgb(235, Theme.Surface),
                Theme.Text);
        }
        var x = window.Left + window.Width / 2 - Width / 2;
        var y = window.Top - Height - 2;
        var wa = Screen.FromRectangle(window).WorkingArea;
        if (y < wa.Top) y = window.Top + 6; // full screen / upar chipki khidki: andar
        var p = new Point(Math.Clamp(x, wa.Left, Math.Max(wa.Left, wa.Right - Width)), y);
        if (Location != p) { Location = p; DrawPill(_last, Theme.AgentColor(Agent), paused ? Color.FromArgb(235, 0x51, 0x3A, 0x20) : Color.FromArgb(235, Theme.Surface), Theme.Text); }
        ShowNoActivate(); // topmost dobara (full screen ke upar)
    }

    private static string Short(string s) => s.Length == 0 ? "kaam kar raha" : s.Length > 34 ? s[..33] + "…" : s;

}

// Gol Stop button: sheesha gola + dhadakti laal ring + ■. Khidki ke andar
// neeche-daayein kone par. Click = sirf us agent ki Pause/Chalao.
public sealed class StopButton : LayeredForm
{
    private const int Box = 58;
    private readonly System.Windows.Forms.Timer _ring = new() { Interval = 90 };
    private double _phase;
    private bool _paused;
    public string Agent { get; }

    public StopButton(string agent) : base(clickThrough: false)
    {
        Agent = agent;
        Cursor = Cursors.Hand;
        Size = new Size(Box, Box);
        _ring.Tick += (_, _) => { _phase += 0.45; if (Visible) Draw(); };
    }

    public void Place(Rectangle window, bool paused)
    {
        _paused = paused;
        var p = new Point(window.Right - Box - 10, window.Bottom - Box - 10);
        if (Location != p) Location = p;
        if (!Visible) ShowNoActivate();
        if (!_ring.Enabled) _ring.Start();
        Draw();
        ShowNoActivate();
    }

    public void HideButton() { _ring.Stop(); if (Visible) Hide(); }

    private void Draw()
    {
        using var bmp = new Bitmap(Box, Box, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            var c = Box / 2f;
            // Dhadakti ring: bahar failti, ghulti hui (sirf button ke aas-paas).
            var t = (float)((Math.Sin(_phase) + 1) / 2);
            var ringR = 20 + t * 7;
            using (var ring = new Pen(Color.FromArgb((int)(170 * (1 - t) + 40), 0xFF, 0x45, 0x3A), 2.4f))
                g.DrawEllipse(ring, c - ringR, c - ringR, ringR * 2, ringR * 2);
            // Sheesha gola.
            var body = new RectangleF(c - 21, c - 21, 42, 42);
            using (var fill = new SolidBrush(Color.FromArgb(215, 0x1C, 0x1C, 0x1E)))
                g.FillEllipse(fill, body);
            using (var edge = new Pen(Color.FromArgb(255, 0xFF, 0x45, 0x3A), 2f))
                g.DrawEllipse(edge, body);
            // ■ rukna / ▶ chalana
            using var ink = new SolidBrush(Color.FromArgb(255, 0xFF, 0x45, 0x3A));
            if (_paused)
            {
                var tri = new[] { new PointF(c - 6, c - 9), new PointF(c - 6, c + 9), new PointF(c + 10, c) };
                g.FillPolygon(ink, tri);
            }
            else g.FillRectangle(ink, c - 7, c - 7, 14, 14);
        }
        Render(bmp);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left) Agents.TogglePaused(Agent);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _ring.Dispose();
        base.Dispose(disposing);
    }
}

public sealed class CursorHint : PillForm
{
    private string _agent = "";
    public CursorHint() : base(clickThrough: true) { }

    public void ShowFor(string agent, Point cursor)
    {
        if (agent != _agent || !Visible)
        {
            _agent = agent;
            if (!Visible) ShowNoActivate();
            DrawPill($"{agent} yahan kaam kar raha hai — control lena hai to laal Stop dabao",
                Theme.AgentColor(agent), Color.FromArgb(240, Theme.Bg), Theme.Text, 8f);
        }
        var p = new Point(cursor.X + 18, cursor.Y + 20);
        if (Math.Abs(p.X - Left) + Math.Abs(p.Y - Top) > 2)
        {
            Location = p;
            DrawPill($"{agent} yahan kaam kar raha hai — control lena hai to laal Stop dabao",
                Theme.AgentColor(agent), Color.FromArgb(240, Theme.Bg), Theme.Text, 8f);
        }
    }

    public void HideHint() { if (Visible) Hide(); _agent = ""; }
}

public sealed class FullscreenPill : PillForm
{
    private readonly Action _onClick;
    private string _last = "";
    public FullscreenPill(Action onClick) : base(clickThrough: false) { _onClick = onClick; Cursor = Cursors.Hand; }

    public void ShowOn(Rectangle screen, int agents, bool paused)
    {
        var text = paused ? "Hark: sab ruke · Chalao" : $"Hark: {agents} agent kaam kar rahe · Sab roko (Ctrl+Alt+P)";
        if (text != _last || !Visible)
        {
            _last = text;
            if (!Visible) ShowNoActivate();
            DrawPill(text, paused ? Theme.Danger : Theme.Accent, Color.FromArgb(235, Theme.Bg), Theme.Text);
        }
        var p = new Point(screen.Left + screen.Width / 2 - Width / 2, screen.Top + 4);
        if (Location != p) { Location = p; DrawPill(_last, paused ? Theme.Danger : Theme.Accent, Color.FromArgb(235, Theme.Bg), Theme.Text); }
        ShowNoActivate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left) _onClick();
    }
}

// Malik ka pakka niyam (2026-12-13 raat, sudhaar ke baad): agent jis
// tab/application me kaam kare, malik wahan kaam NA kar sake, chhed na
// sake — jab tak laal Stop button dabakar agent band (Pause) na kar de.
// Malik ke click/type/wheel us khidki me roke jaate hain (Stop button aur
// HarkDesktop ki apni khidkiyaan chhodkar); cursor par floating sandesh
// dikhta hai ki control lena hai to Stop dabao. Ctrl+Alt+P (sab Pause)
// hamesha khula raasta hai. Agent Pause ho jaaye to khidki malik ki.
public static class AgentGuard
{
    // Is khidki par kaam kar raha (na ruka) agent ka naam, warna null.
    public static string? BlockedAgent(IntPtr root)
    {
        if (root == IntPtr.Zero) return null;
        var holder = WindowLeases.Holder((long)root) ?? WindowLocks.Holder((long)root);
        if (holder != null && !Agents.IsPaused(holder)) return holder;
        foreach (var a in Agents.Active(2))
            if (!a.Paused && a.TargetHandle == (long)root) return a.Name;
        return null;
    }
}

// Ye hook malik ke asli input ka samay bhi likhta hai (foreground guard).
// Agent ke apne click (SendInput
// = injected, PostMessage = hook tak aata hi nahi) ko nahi ginta.
// Saath me malik ke asli input (mouse dabana/ghumaana-chhod, keyboard) ka
// samay OwnerActivity me likhta hai — foreground guard isi se jaanta hai ki
// malik abhi kaam kar raha hai. HarkDesktop ki apni khidki (panel/Pause/
// ijazat) par click malik ki ijazat hai, "vyast" nahi ginta.
public sealed class TakeoverHook : IDisposable
{
    private delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [StructLayout(LayoutKind.Sequential)] private struct MsLl { public Point Pt; public int Data, Flags, Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KbLl { public int Vk, Scan, Flags, Time; public IntPtr Extra; }

    private readonly HookProc _mouseProc, _keyProc;
    private IntPtr _hook, _keyHook;
    private readonly Action<string> _paused;

    public TakeoverHook(Action<string> onPaused)
    {
        _paused = onPaused; _ = _paused; // ab click-pause nahi; callback bhavishya ke liye
        _mouseProc = MouseCallback;
        _keyProc = KeyCallback;
        try { _hook = SetWindowsHookEx(14, _mouseProc, GetModuleHandle(null), 0); } catch { _hook = IntPtr.Zero; }
        try { _keyHook = SetWindowsHookEx(13, _keyProc, GetModuleHandle(null), 0); } catch { _keyHook = IntPtr.Zero; }
    }

    public bool Active => _hook != IntPtr.Zero;

    // v0.6.6: the single decision both hooks use (selftest calls it with
    // real windows). The owner's real (non-injected) click/type/wheel on a
    // window an unpaused agent works in is swallowed; HarkDesktop's own
    // windows (red Stop, panel) and the agent's injected input always pass.
    public static bool ShouldBlockOwnerInput(IntPtr root, bool injected) =>
        !injected && root != IntPtr.Zero && !CommandHandler.IsOwnWindow(root) && AgentGuard.BlockedAgent(root) != null;

    private IntPtr MouseCallback(int code, IntPtr w, IntPtr l)
    {
        try
        {
            var msg = (int)w;
            // Button dabana/chhodna, double-click, wheel — sab malik ka haath.
            if (code >= 0 && msg is 0x0201 or 0x0202 or 0x0203 or 0x0204 or 0x0205
                    or 0x0207 or 0x0208 or 0x0209 or 0x020A or 0x020E)
            {
                var info = Marshal.PtrToStructure<MsLl>(l);
                var injected = (info.Flags & 0x1) != 0;
                var top = GetAncestor(WindowFromPoint(info.Pt), 2); // GA_ROOT
                if (ShouldBlockOwnerInput(top, injected)) return (IntPtr)1;
                if (!injected && !CommandHandler.IsOwnWindow(top) && msg is 0x0201 or 0x0204 or 0x0207 or 0x020A)
                    OwnerActivity.Note();
            }
        }
        catch { }
        return CallNextHookEx(_hook, code, w, l);
    }

    private IntPtr KeyCallback(int code, IntPtr w, IntPtr l)
    {
        try
        {
            var msg = (int)w;
            if (code >= 0 && msg is 0x0100 or 0x0101 or 0x0104 or 0x0105)
            {
                var info = Marshal.PtrToStructure<KbLl>(l);
                var injected = (info.Flags & 0x10) != 0; // LLKHF_INJECTED
                var fg = Native.GetForegroundWindow();
                // Ctrl+Alt+P = pause all, always open.
                var hotkey = info.Vk == 0x50
                    && (GetAsyncKeyState(0x11) & 0x8000) != 0
                    && (GetAsyncKeyState(0x12) & 0x8000) != 0;
                if (!hotkey && ShouldBlockOwnerInput(GetAncestor(fg, 2), injected)) return (IntPtr)1;
                if (!injected && !CommandHandler.IsOwnWindow(fg) && msg is 0x0100 or 0x0104) OwnerActivity.Note();
            }
        }
        catch { }
        return CallNextHookEx(_keyHook, code, w, l);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
        if (_keyHook != IntPtr.Zero) UnhookWindowsHookEx(_keyHook);
        _hook = _keyHook = IntPtr.Zero;
    }
}
