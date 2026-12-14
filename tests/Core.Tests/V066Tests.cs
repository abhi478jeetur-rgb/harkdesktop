using System.Drawing;
using HarkDesktop;
using Xunit;

namespace HarkDesktop.Tests;

// v0.6.6: smooth cursor, distinct colours, overlay/panel rules, click evidence.
public class V066Tests
{
    [Theory]
    [InlineData(100, 100, 900, 500)]
    [InlineData(1800, 900, 40, 60)]
    [InlineData(300, 300, 340, 310)]
    public void Glide_has_no_teleport_and_eases_in_and_out(int x1, int y1, int x2, int y2)
    {
        var from = new Point(x1, y1); var to = new Point(x2, y2);
        var frames = GlidePlan.Frames(from, to, 8);
        var dist = GlidePlan.Distance(from, to);
        var dur = GlidePlan.DurationMs(dist);
        Assert.InRange(dur, 170, 720);
        Assert.Equal(to, frames[^1]);
        var steps = new List<double>();
        var prev = from;
        foreach (var p in frames) { steps.Add(GlidePlan.Distance(prev, p)); prev = p; }
        // Biggest single frame jump stays a small share of the path (no teleport).
        var maxStep = steps.Max();
        Assert.True(maxStep <= Math.Max(4, dist * 0.06), $"max step {maxStep:0.0}px of {dist:0}px");
        // Eased: first and last frames are slower than the middle.
        var mid = steps[steps.Count / 2];
        Assert.True(steps[0] < mid && steps[^2] < mid, $"start {steps[0]:0.0}, mid {mid:0.0}, end {steps[^2]:0.0}");
        // Progress towards the target never goes backwards.
        double last = double.MaxValue;
        foreach (var p in frames)
        {
            var d = GlidePlan.Distance(p, to);
            Assert.True(d <= last + 1.5, "went backwards");
            last = d;
        }
    }

    [Fact]
    public void Glide_duration_grows_with_distance()
    {
        Assert.True(GlidePlan.DurationMs(50) < GlidePlan.DurationMs(400));
        Assert.True(GlidePlan.DurationMs(400) < GlidePlan.DurationMs(1600));
        Assert.Equal(0, GlidePlan.DurationMs(1));
    }

    [Fact]
    public void Agents_get_distinct_colours_until_palette_runs_out()
    {
        AgentColors.Reset();
        var names = new[] { "Hark", "Agent2", "agent-3", "Coder", "Writer", "Tester", "Research", "Ops" };
        var slots = names.Select(n => AgentColors.Slot(n, 8)).ToList();
        Assert.Equal(8, slots.Distinct().Count());
        Assert.Equal(slots[0], AgentColors.Slot("hark", 8)); // stable, case-insensitive
    }

    [Fact]
    public void Overlays_only_on_front_window()
    {
        Assert.Equal((true, true, true), OverlayRules.For(isFront: true, paused: false));
        Assert.Equal((false, true, true), OverlayRules.For(isFront: true, paused: true));
        Assert.Equal((false, false, false), OverlayRules.For(isFront: false, paused: false));
        Assert.Equal((false, false, false), OverlayRules.For(isFront: false, paused: true));
    }

    [Fact]
    public void Panel_closed_by_owner_never_reopens_by_itself()
    {
        var g = new PanelGate();
        Assert.True(g.ShouldShow(auto: true));
        g.ClosedByOwner();
        for (var i = 0; i < 50; i++) Assert.False(g.ShouldShow(auto: true));
        Assert.True(g.ShouldShow(auto: false)); // owner presses H again
        Assert.True(g.ShouldShow(auto: true));
        Assert.True(new PanelGate(userClosed: true).UserClosed); // survives restart
    }

    [Fact]
    public void Click_evidence_is_honest()
    {
        Assert.True(ClickEvidence.Judge(new(true, false, 0, 0, false)).Verified);
        Assert.True(ClickEvidence.Judge(new(false, true, 0, 0, false)).Verified);
        Assert.True(ClickEvidence.Judge(new(false, false, 3, 0, false)).Verified);
        var hover = ClickEvidence.Judge(new(false, false, 0, 40, false));
        Assert.False(hover.Verified);
        Assert.StartsWith("weak", hover.Evidence);
        Assert.False(ClickEvidence.Judge(new(false, false, 0, 0, false)).Verified);
        var a = new byte[] { 10, 10, 10, 10 };
        var b = new byte[] { 10, 90, 10, 90 };
        var (outside, inside) = ClickEvidence.Diff(a, b, new[] { false, false, true, true });
        Assert.Equal(50, outside);
        Assert.Equal(50, inside);
    }
}
