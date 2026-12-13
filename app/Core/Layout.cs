using System.Drawing;
using System.Text.RegularExpressions;

namespace HarkDesktop;

// ---------------------------------------------------------------------------
// OCR shabdon ko saaf hisson me baantna (Windows se aazaad, unit test hota hai).
// Pehle "Pause" ke saath bagal ke icon "aQ lii" ek hi ref me ghul jaate the.
// Ab: chhota khaali gap bhi alag karta hai, dabbe (button) ki seema par alag,
// aur icon-jaise kachre shabd alag "icon?" ref me — button ka ref saaf rehta hai.
// ---------------------------------------------------------------------------
public static class OcrGrouping
{
    public sealed record Word(string Text, Rectangle Box, bool Boxed);
    public sealed record Group(string Text, Rectangle Box, string Kind);

    // Icon/glyph ko OCR aksar "aQ", "lii", "|", "@" padhta hai.
    public static bool IsNoise(string w)
    {
        var t = w.Trim();
        if (t.Length == 0) return true;
        var alnum = t.Count(char.IsLetterOrDigit);
        if (alnum == 0) return true;
        if (alnum * 2 < t.Length) return true;
        if (t.Length <= 3)
        {
            if (t.All(c => "il1|!IjJ".Contains(c)) && t.Length >= 2) return true;
            // beech me chhota->bada (aQ, xB): shabd nahi, glyph hai
            for (var i = 1; i < t.Length; i++)
                if (char.IsLower(t[i - 1]) && char.IsUpper(t[i])) return true;
        }
        return false;
    }

    public static List<Group> GroupLine(IReadOnlyList<Word> words)
    {
        var groups = new List<Group>();
        if (words.Count == 0) return groups;
        var ordered = words.OrderBy(w => w.Box.Left).ToList();
        var medianH = ordered.Select(w => w.Box.Height).OrderBy(h => h).ElementAt(ordered.Count / 2);
        var cur = new List<Word>();
        void Flush()
        {
            if (cur.Count == 0) return;
            var clean = cur.Where(w => !IsNoise(w.Text)).ToList();
            var noise = cur.Where(w => IsNoise(w.Text)).ToList();
            if (clean.Count > 0)
                groups.Add(new Group(string.Join(" ", clean.Select(w => w.Text)), Union(clean),
                    clean.All(w => w.Boxed) ? "box" : "text"));
            foreach (var n in noise)
                groups.Add(new Group(n.Text, n.Box, "icon?"));
            cur = new List<Word>();
        }
        Word? prev = null;
        foreach (var w in ordered)
        {
            if (prev != null)
            {
                var gap = w.Box.Left - prev.Box.Right;
                var split = gap > Math.Max(4, medianH * 0.9)      // saaf khaali jagah
                    || w.Boxed != prev.Boxed                        // dabbe ki seema
                    || IsNoise(w.Text) != IsNoise(prev.Text) && gap > medianH * 0.35;
                if (split) Flush();
            }
            cur.Add(w);
            prev = w;
        }
        Flush();
        return groups;
    }

    // Do baar OCR (seedha + ulta-rang) ke hisse jodo: jo jagah pehle se hai
    // usse dobara mat jodo.
    public static List<Group> Merge(IEnumerable<Group> primary, IEnumerable<Group> extra)
    {
        var list = primary.ToList();
        foreach (var e in extra)
        {
            if (list.Any(p => Overlap(p.Box, e.Box) > 0.4)) continue;
            list.Add(e);
        }
        return list;
    }

    public static double Overlap(Rectangle a, Rectangle b)
    {
        var i = Rectangle.Intersect(a, b);
        if (i.IsEmpty) return 0;
        var small = Math.Min(a.Width * a.Height, b.Width * b.Height);
        return small <= 0 ? 0 : (double)(i.Width * i.Height) / small;
    }

    public static Rectangle Union(IEnumerable<Word> ws)
    {
        var l = ws.ToList();
        return Rectangle.FromLTRB(l.Min(w => w.Box.Left), l.Min(w => w.Box.Top),
            l.Max(w => w.Box.Right), l.Max(w => w.Box.Bottom));
    }

    // Tap se pehle dobara padha text ref ke text se kitna milta hai (0..1).
    public static double Similarity(string a, string b)
    {
        string N(string s) => Regex.Replace(s.ToLowerInvariant(), @"[^\p{L}\p{N}]", "");
        var x = N(a); var y = N(b);
        if (x.Length == 0 || y.Length == 0) return 0;
        if (x == y) return 1;
        if (x.Contains(y) || y.Contains(x)) return (double)Math.Min(x.Length, y.Length) / Math.Max(x.Length, y.Length) * 0.5 + 0.5;
        var d = new int[x.Length + 1, y.Length + 1];
        for (var i = 0; i <= x.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= y.Length; j++) d[0, j] = j;
        for (var i = 1; i <= x.Length; i++)
            for (var j = 1; j <= y.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                    d[i - 1, j - 1] + (x[i - 1] == y[j - 1] ? 0 : 1));
        return 1.0 - (double)d[x.Length, y.Length] / Math.Max(x.Length, y.Length);
    }
}

// ---------------------------------------------------------------------------
// Dhacha "bahut chhota" (sirf frame: Minimize/Maximize/Close/System) — tab
// OCR naksha bhi do. Pehle sirf poora khaali hone par OCR chalta tha, isliye
// Calculator (UWP) aadha dikhta tha.
// ---------------------------------------------------------------------------
public static class TreeHeuristics
{
    private static readonly string[] FrameNames =
    {
        "minimize", "minimise", "maximize", "maximise", "restore", "close", "system",
        "system menu bar", "system menu", "application", "title bar", "titlebar",
    };

    public static string LabelOf(string line)
    {
        var m = Regex.Match(line, "\"([^\"]*)\"");
        return m.Success ? m.Groups[1].Value.Trim() : "";
    }

    public static bool IsFrameLine(string line, string windowTitle = "")
    {
        var label = LabelOf(line).ToLowerInvariant();
        if (label.Length == 0) return true;
        if (windowTitle.Length > 0 && label == windowTitle.ToLowerInvariant()) return true;
        return FrameNames.Contains(label);
    }

    public static bool IsTiny(IReadOnlyList<string> lines, string windowTitle = "") =>
        lines.Count(l => !IsFrameLine(l, windowTitle)) <= 2;

    public static bool HasEditor(IReadOnlyList<string> lines) =>
        lines.Any(l => l.Contains("[edit]") || l.Contains("[document]"));
}

// ---------------------------------------------------------------------------
// Khidkiyaan sajana (tile): barabar aakaar, tay jagah, koi kisi ko na dhake,
// aur malik ki khidki (chat) apni jagah bani rahe.
// ---------------------------------------------------------------------------
public static class TileLayout
{
    public static List<Rectangle> Compute(Rectangle work, int count, Rectangle? keep = null,
        string mode = "grid", int gap = 6)
    {
        var result = new List<Rectangle>();
        if (count <= 0) return result;
        var region = keep is Rectangle k && k.IntersectsWith(work) ? FreeRegion(work, k) : work;
        if (region.Width < 120 || region.Height < 90) region = work; // jagah hi nahi: poora kshetra
        int cols, rows;
        if (mode == "rows") { cols = 1; rows = count; }
        else if (mode == "cols") { cols = count; rows = 1; }
        else
        {
            // Aisi jaali jisme har khidki ~16:10 ke paas rahe.
            (cols, rows) = (1, count);
            var best = double.MaxValue;
            for (var c = 1; c <= count; c++)
            {
                var r = (count + c - 1) / c;
                var w = (region.Width - gap * (c + 1)) / (double)c;
                var h = (region.Height - gap * (r + 1)) / (double)r;
                if (w < 40 || h < 40) continue;
                var score = Math.Abs(Math.Log(w / h / 1.6)) + (c * r - count) * 0.15;
                if (score < best) { best = score; cols = c; rows = r; }
            }
        }
        var cw = Math.Max(40, (region.Width - gap * (cols + 1)) / cols);
        var ch = Math.Max(40, (region.Height - gap * (rows + 1)) / rows);
        for (var i = 0; i < count; i++)
        {
            var c = i % cols;
            var r = i / cols;
            result.Add(new Rectangle(region.Left + gap + c * (cw + gap), region.Top + gap + r * (ch + gap), cw, ch));
        }
        return result;
    }

    // Malik ki khidki ke bahar sabse badi saaf patti.
    public static Rectangle FreeRegion(Rectangle work, Rectangle keep)
    {
        var k = Rectangle.Intersect(work, keep);
        var candidates = new[]
        {
            Rectangle.FromLTRB(work.Left, work.Top, k.Left, work.Bottom),   // baayein
            Rectangle.FromLTRB(k.Right, work.Top, work.Right, work.Bottom), // daayein
            Rectangle.FromLTRB(work.Left, work.Top, work.Right, k.Top),     // upar
            Rectangle.FromLTRB(work.Left, k.Bottom, work.Right, work.Bottom), // neeche
        };
        return candidates.Where(c => c.Width > 0 && c.Height > 0)
            .OrderByDescending(c => (long)c.Width * c.Height).FirstOrDefault(work);
    }
}

// ---------------------------------------------------------------------------
// Malik ka haath sabse upar: malik ka asli (inject na kiya) click us window
// par jahan koi agent likh raha hai = us agent ko turant roko.
// ---------------------------------------------------------------------------
public static class Takeover
{
    public static string? AgentToPause(bool injected, long windowUnderCursor, Func<long, string?> leaseHolder)
    {
        if (injected || windowUnderCursor == 0) return null;
        return leaseHolder(windowUnderCursor);
    }
}

// ---------------------------------------------------------------------------
// Foreground guard: malik khud haal me (asli mouse/keyboard, inject nahi)
// kaam kar raha ho to agent saamne wala kaam (focus lena, asli mouse/
// keyboard) na kare — focus ki daud aur akshar bigadne ki jad yahi hai.
// Background kaam (pattern/PostMessage) isse nahi rukta. idleMs < 0 matlab
// malik ka input kabhi dikha hi nahi — tab rok nahi (hook na chale to bhi
// agent atke nahi; Pause/takeover tab bhi malik ke haath me hain).
// ---------------------------------------------------------------------------
public static class ForegroundGuard
{
    public const int DefaultQuietMs = 3000;

    public static bool OwnerBusy(long idleMs, int quietMs = DefaultQuietMs) =>
        idleMs >= 0 && idleMs < Math.Clamp(quietMs, 0, 60000);
}
