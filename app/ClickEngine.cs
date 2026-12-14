using System.Drawing;
using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;

namespace HarkDesktop;

// ---------------------------------------------------------------------------
// v0.6.6: clicks that land in Chrome / Edge / Electron / UWP, and are checked.
//
// Chromium ignores most synthetic mouse messages and only builds its UIA tree
// once an assistive client asks for it. So, in this order:
//  1. Wake Chromium accessibility (WM_GETOBJECT to the window and its
//     Chrome_RenderWidgetHostHWND children), then use UIA: Invoke, then
//     LegacyIAccessible DoDefaultAction, then Toggle/Select/Expand. For an
//     OCR or x/y click the element is found with UIA ElementFromPoint.
//  2. Posted click to the deepest child (Chrome_RenderWidgetHostHWND) with
//     its own client coordinates.
//  3. Controlled foreground click (CommandHandler): only with the owner's
//     permission, respects lease/lock/owner-busy, then gives focus back.
// Every step is checked (UI tree change, new window, or pixels changed
// outside the control). Nothing is reported as done without evidence.
// ---------------------------------------------------------------------------
public static class ChromiumA11y
{
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);

    private const uint WmGetObject = 0x003D;
    private static readonly Dictionary<IntPtr, DateTime> Woken = new();

    public static bool IsChromiumTree(IntPtr root) =>
        BackgroundInput.IsChromium(root) || Native.ChildWindows(root, "Chrome_RenderWidgetHostHWND").Any();

    // Returns true when this call sent the wake-up (first time, or after 5 min).
    public static bool Wake(IntPtr root)
    {
        if (root == IntPtr.Zero || !IsChromiumTree(root)) return false;
        lock (Woken)
        {
            if (Woken.TryGetValue(root, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(5)) return false;
            Woken[root] = DateTime.UtcNow;
        }
        var targets = new List<IntPtr> { root };
        targets.AddRange(Native.ChildWindows(root, "Chrome_RenderWidgetHostHWND"));
        foreach (var h in targets)
        {
            // OBJID_CLIENT (-4) and UiaRootObjectId (-25): Chromium turns on
            // renderer accessibility when a client asks for either.
            SendMessageTimeout(h, WmGetObject, IntPtr.Zero, new IntPtr(-4), 0x0002, 300, out _);
            SendMessageTimeout(h, WmGetObject, IntPtr.Zero, new IntPtr(-25), 0x0002, 300, out _);
        }
        return true;
    }
}

public static class ClickEngine
{
    private static readonly UIA3Automation Uia = new();
    private const int GridW = 64, GridH = 48;

    public sealed record Sig(byte[] Cells, bool[] Mask, bool[] Noisy);

    // Grayscale grid of the window (PrintWindow, works in background).
    private static byte[]? Grid(IntPtr h)
    {
        using var bmp = Native.PrintWindowBitmap(h);
        if (bmp == null) return null;
        using var small = new Bitmap(GridW, GridH);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            g.DrawImage(bmp, 0, 0, GridW, GridH);
        }
        var cells = new byte[GridW * GridH];
        for (var y = 0; y < GridH; y++)
            for (var x = 0; x < GridW; x++)
            {
                var p = small.GetPixel(x, y);
                cells[y * GridW + x] = (byte)((p.R * 30 + p.G * 59 + p.B * 11) / 100);
            }
        return cells;
    }

    // Two grabs 120 ms apart mark cells that change by themselves (caret,
    // spinner, video) so they never count as evidence.
    public static Sig? Capture(IntPtr h, Rectangle targetScreen)
    {
        var a = Grid(h);
        if (a == null) return null;
        Thread.Sleep(120);
        var b = Grid(h) ?? a;
        var mask = new bool[a.Length];
        var noisy = new bool[a.Length];
        if (Native.GetWindowRectPublic(h, out var wr) && wr.Width > 0 && wr.Height > 0)
        {
            var t = Rectangle.Inflate(targetScreen, 8, 8);
            for (var y = 0; y < GridH; y++)
                for (var x = 0; x < GridW; x++)
                {
                    var cell = new Rectangle(wr.Left + x * wr.Width / GridW, wr.Top + y * wr.Height / GridH,
                        Math.Max(1, wr.Width / GridW), Math.Max(1, wr.Height / GridH));
                    mask[y * GridW + x] = cell.IntersectsWith(t);
                }
        }
        for (var i = 0; i < a.Length; i++) noisy[i] = Math.Abs(a[i] - b[i]) > 10;
        return new Sig(b, mask, noisy);
    }

    public static (double Outside, double Inside) Changed(Sig before, IntPtr h)
    {
        var now = Grid(h);
        if (now == null || now.Length != before.Cells.Length) return (0, 0);
        var a = new List<byte>(); var b = new List<byte>(); var m = new List<bool>();
        for (var i = 0; i < now.Length; i++)
        {
            if (before.Noisy[i]) continue;
            a.Add(before.Cells[i]); b.Add(now[i]); m.Add(before.Mask[i]);
        }
        return ClickEvidence.Diff(a.ToArray(), b.ToArray(), m.ToArray());
    }

    public static HashSet<IntPtr> AppWindows(uint pid) =>
        Native.VisibleWindows().Where(w => w.Pid == pid).Select(w => w.Handle).ToHashSet();

    // UIA element under a screen point, only if it belongs to this window.
    public static AutomationElement? ElementAt(IntPtr root, int x, int y)
    {
        try
        {
            var el = Uia.FromPoint(new Point(x, y));
            if (el == null) return null;
            var h = el.Properties.NativeWindowHandle.ValueOrDefault;
            var walker = el;
            for (var i = 0; i < 40 && walker != null; i++)
            {
                var wh = walker.Properties.NativeWindowHandle.ValueOrDefault;
                if (wh != IntPtr.Zero && Native.GetAncestorRoot(wh) == root) return el;
                walker = walker.Parent;
            }
            return h != IntPtr.Zero && Native.GetAncestorRoot(h) == root ? el : null;
        }
        catch { return null; }
    }

    // Text leaves have no actions: climb to the nearest control that has one.
    public static AutomationElement Actionable(AutomationElement el)
    {
        var cur = el;
        for (var i = 0; i < 5 && cur != null; i++)
        {
            try
            {
                if (cur.Patterns.Invoke.IsSupported || cur.Patterns.Toggle.IsSupported
                    || cur.Patterns.SelectionItem.IsSupported || cur.Patterns.ExpandCollapse.IsSupported)
                    return cur;
                var legacy = cur.Patterns.LegacyIAccessible.PatternOrDefault;
                if (legacy != null && !string.IsNullOrEmpty(legacy.DefaultAction.ValueOrDefault)) return cur;
            }
            catch { }
            cur = cur.Parent;
        }
        return el;
    }

    public static bool Invoke(AutomationElement el)
    {
        try { var p = el.Patterns.Invoke.PatternOrDefault; if (p == null) return false; p.Invoke(); return true; }
        catch { return false; }
    }

    public static bool DefaultAction(AutomationElement el)
    {
        try
        {
            var p = el.Patterns.LegacyIAccessible.PatternOrDefault;
            if (p == null || string.IsNullOrEmpty(p.DefaultAction.ValueOrDefault)) return false;
            p.DoDefaultAction();
            return true;
        }
        catch { return false; }
    }

    public static bool OtherPattern(AutomationElement el)
    {
        try
        {
            var t = el.Patterns.Toggle.PatternOrDefault; if (t != null) { t.Toggle(); return true; }
            var s = el.Patterns.SelectionItem.PatternOrDefault; if (s != null) { s.Select(); return true; }
            var e = el.Patterns.ExpandCollapse.PatternOrDefault; if (e != null) { e.Expand(); return true; }
        }
        catch { }
        return false;
    }
}
