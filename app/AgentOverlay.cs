using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace HarkDesktop;

// ---------------------------------------------------------------------------
// Kai agent saamne: malik ko har pal pata rahe kaun kahaan hai, aur haath
// hamesha malik ka.
//  - AgentBadge: jis khidki par agent kaam kar raha hai, uske upar wale kinare
//    par chhoti goli "● Naam · Roko" — wahi click = sirf us agent ki Pause,
//    dobara = Chalao. Kahin aur click se kuch nahi rukta (galti se nahi).
//  - CursorHint: malik ka cursor us khidki par jaaye jahan agent likh raha hai
//    to cursor ke paas "Naam yahan kaam kar raha hai — control lena ho to ek
//    baar click karein". Click (asli, malik ka) = us agent ki Pause.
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

public sealed class AgentBadge : PillForm
{
    public string Agent { get; }
    private string _last = "";

    public AgentBadge(string agent) : base(clickThrough: false)
    {
        Agent = agent;
        Cursor = Cursors.Hand;
    }

    // Khidki ke upar wale kinare ke beech me (screen ke upar ho to andar).
    public void Place(Rectangle window, bool paused, string doing)
    {
        var text = paused ? $"{Agent} ruka · Chalao" : $"{Agent} · {Short(doing)} · Roko";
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

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left) Agents.TogglePaused(Agent);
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
            DrawPill($"{agent} yahan kaam kar raha hai — control lena ho to ek baar click karein",
                Theme.AgentColor(agent), Color.FromArgb(240, Theme.Bg), Theme.Text, 8f);
        }
        var p = new Point(cursor.X + 18, cursor.Y + 20);
        if (Math.Abs(p.X - Left) + Math.Abs(p.Y - Top) > 2)
        {
            Location = p;
            DrawPill($"{agent} yahan kaam kar raha hai — control lena ho to ek baar click karein",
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

// Malik ka asli click (inject nahi kiya) us khidki par jahan kisi agent ki
// lease hai = us agent ki turant Pause. Agent ke apne click (SendInput =
// injected, PostMessage = hook tak aata hi nahi) ko nahi ginta.
public sealed class TakeoverHook : IDisposable
{
    private delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [StructLayout(LayoutKind.Sequential)] private struct MsLl { public Point Pt; public int Data, Flags, Time; public IntPtr Extra; }

    private readonly HookProc _proc;
    private IntPtr _hook;
    private readonly Action<string> _paused;

    public TakeoverHook(Action<string> onPaused)
    {
        _paused = onPaused;
        _proc = Callback;
        try { _hook = SetWindowsHookEx(14, _proc, GetModuleHandle(null), 0); } catch { _hook = IntPtr.Zero; }
    }

    public bool Active => _hook != IntPtr.Zero;

    private IntPtr Callback(int code, IntPtr w, IntPtr l)
    {
        try
        {
            var msg = (int)w;
            if (code >= 0 && (msg == 0x0201 || msg == 0x0204)) // L/R button down
            {
                var info = Marshal.PtrToStructure<MsLl>(l);
                var injected = (info.Flags & 0x1) != 0;
                var top = GetAncestor(WindowFromPoint(info.Pt), 2); // GA_ROOT
                if (!CommandHandler.IsOwnWindow(top))
                {
                    var agent = Takeover.AgentToPause(injected, (long)top, WindowLeases.Holder);
                    if (agent != null && !Agents.IsPaused(agent))
                    {
                        Agents.SetPaused(agent, true);
                        _paused(agent);
                    }
                }
            }
        }
        catch { }
        return CallNextHookEx(_hook, code, w, l);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }
}
