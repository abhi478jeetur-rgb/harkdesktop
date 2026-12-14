using System.Drawing;

namespace HarkDesktop;

// ---------------------------------------------------------------------------
// v0.6.6: smooth agent cursor.
// The old path added random tremor, overshoot and a fixed per-step sleep, so
// the overlay jumped on slow frames. GlidePlan is sampled by elapsed time:
// a frame that comes late just lands further along the same eased curve, so
// the cursor never teleports. Pure math so Linux unit tests can check it.
// ---------------------------------------------------------------------------
public static class GlidePlan
{
    // Duration grows with distance (Fitts-like) but stays short and readable.
    public static int DurationMs(double distance) =>
        distance < 2 ? 0 : (int)Math.Clamp(170 + 120 * Math.Log2(1 + distance / 60.0), 170, 720);

    // Ease-in-out (smoothstep of order 5, "minimum jerk"): zero speed and
    // zero acceleration at both ends.
    public static double Ease(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * t * (10 - 15 * t + 6 * t * t);
    }

    // Position at time t (0..1) on a gentle arc (bow = 6% of distance,
    // fixed side) from `from` to `to`. Deterministic: no jitter, no overshoot.
    public static PointF At(Point from, Point to, double t)
    {
        var s = Ease(t);
        double dx = to.X - from.X, dy = to.Y - from.Y;
        var dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < 1) return to;
        double nx = -dy / dist, ny = dx / dist;
        var bow = Math.Min(40, dist * 0.06);
        // Quadratic bezier with the control point off the midpoint.
        double cx = from.X + dx / 2 + nx * bow, cy = from.Y + dy / 2 + ny * bow;
        var u = 1 - s;
        return new PointF(
            (float)(u * u * from.X + 2 * u * s * cx + s * s * to.X),
            (float)(u * u * from.Y + 2 * u * s * cy + s * s * to.Y));
    }

    // Frames at a fixed frame period (for tests and for a preview): the
    // runtime samples At() by real elapsed time instead.
    public static List<Point> Frames(Point from, Point to, int frameMs = 8)
    {
        var dur = DurationMs(Distance(from, to));
        var list = new List<Point>();
        if (dur == 0) { list.Add(to); return list; }
        for (var ms = frameMs; ms < dur; ms += frameMs)
        {
            var p = At(from, to, (double)ms / dur);
            list.Add(new Point((int)Math.Round(p.X), (int)Math.Round(p.Y)));
        }
        list.Add(to);
        return list;
    }

    public static double Distance(Point a, Point b) =>
        Math.Sqrt((double)(a.X - b.X) * (a.X - b.X) + (double)(a.Y - b.Y) * (a.Y - b.Y));

    // Pause on the target before the click lands, like a person does.
    public const int DwellBeforeClickMs = 140;
}

// Distinct colour per agent: slots are handed out in the order agents first
// appear, so two agents never share a colour until there are more agents
// than palette entries (the old name hash could give two agents one colour).
public static class AgentColors
{
    private static readonly object Gate = new();
    private static readonly List<string> Order = new();

    public static int Slot(string? agent, int paletteSize)
    {
        if (string.IsNullOrWhiteSpace(agent) || paletteSize <= 0) return 0;
        lock (Gate)
        {
            var i = Order.FindIndex(a => a.Equals(agent, StringComparison.OrdinalIgnoreCase));
            if (i < 0) { Order.Add(agent); i = Order.Count - 1; }
            return i % paletteSize;
        }
    }

    public static void Reset() { lock (Gate) Order.Clear(); }
}

// ---------------------------------------------------------------------------
// v0.6.6: the owner's rules for overlays and the Live panel, as small pure
// decisions so the same code runs in the app, the selftest and unit tests.
// ---------------------------------------------------------------------------
public static class OverlayRules
{
    // Border, red Stop and name badge: only on the window that is in front.
    // A paused agent keeps its Stop (shown as Resume) and badge but no border.
    public static (bool Border, bool Stop, bool Badge) For(bool isFront, bool paused) =>
        isFront ? (!paused, true, true) : (false, false, false);
}

// The owner closed the panel with H (or ×/minimise): it must stay closed
// until the owner opens it again. Agent commands and permission prompts never
// reopen it on their own. The flag survives restarts (saved in config).
public sealed class PanelGate
{
    public bool UserClosed { get; private set; }
    public PanelGate(bool userClosed = false) { UserClosed = userClosed; }

    public void ClosedByOwner() => UserClosed = true;

    // auto = opened because an agent started work or asked for permission.
    public bool ShouldShow(bool auto)
    {
        if (auto) return !UserClosed;
        UserClosed = false;
        return true;
    }
}

// ---------------------------------------------------------------------------
// v0.6.6: honest click verification. A click counts as verified only on real
// evidence: the UI tree changed, a new window of the app appeared, or pixels
// changed outside the clicked control. A change only inside the control can
// be just a hover highlight, so it is "weak" and never reported as verified.
// ---------------------------------------------------------------------------
public static class ClickEvidence
{
    public sealed record Signal(bool TreeChanged, bool NewWindow, double OutsidePct, double InsidePct, bool FocusMoved);

    public static (bool Verified, string Evidence) Judge(Signal s)
    {
        if (s.TreeChanged) return (true, "ui-tree-changed");
        if (s.NewWindow) return (true, "new-window");
        if (s.OutsidePct >= 0.4) return (true, $"pixels-changed {s.OutsidePct:0.0}%");
        if (s.InsidePct >= 2) return (false, $"weak: only the control changed ({s.InsidePct:0.0}%), may be hover");
        return (false, "no-change-seen");
    }

    // Grayscale grid signature diff: percent of cells whose mean moved > 10/255.
    // `mask` true = cell is inside the clicked control.
    public static (double Outside, double Inside) Diff(byte[] a, byte[] b, bool[] mask)
    {
        if (a.Length != b.Length || a.Length != mask.Length || a.Length == 0) return (100, 100);
        int outN = 0, outC = 0, inN = 0, inC = 0;
        for (var i = 0; i < a.Length; i++)
        {
            var changed = Math.Abs(a[i] - b[i]) > 10;
            if (mask[i]) { inN++; if (changed) inC++; }
            else { outN++; if (changed) outC++; }
        }
        return (outN == 0 ? 0 : 100.0 * outC / outN, inN == 0 ? 0 : 100.0 * inC / inN);
    }
}
