using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace HarkDesktop;

// Teesra raasta: jab app UIA me apna dhacha nahi deta, tab PC par hi screen
// "nichod" kar text-naksha banao — tasveer agent tak nahi jaati, sirf
// chhoti lines: @o4 [button?] "Save" (812,440). Teen parat, sasti se mehngi:
//   1. Chromium jagao: render widget ko WM_GETOBJECT — accessibility chalu.
//   2. Win32 child windows: purane app (class + text + jagah), bina tasveer.
//   3. Windows ki apni OCR (Windows.Media.Ocr, PC par hi, internet nahi):
//      PrintWindow tasveer -> shabd + unke dabbe -> lines + "dabba hai?" andaaza.
// Tasveer ka hash yaad: kuch nahi badla to "same" — dobara mehnat nahi.
public static class ScreenMap
{
    public sealed record Item(string Ref, string Kind, string Text, Rectangle Bounds);

    private static readonly object Gate = new();
    private static Dictionary<string, Rectangle> _refs = new();
    private static string _lastHash = "";
    private static IntPtr _lastHandle;
    private static List<Item> _lastItems = new();
    private static Rectangle _mapWindowRect;
    private static IntPtr _mapHandle;

    public static bool IsMapRef(string r) => r.StartsWith("@o") || r.StartsWith("@w");

    public static Rectangle Resolve(string r)
    {
        lock (Gate)
        {
            if (!_refs.TryGetValue(r, out var b))
                throw new CommandError("stale_ref", $"{r} purane naksha ka hai — dobara 'map' ya 'screen' lo");
            // Andha click kabhi nahi: naksha ke baad window hili/badli to ruk jao.
            if (r.StartsWith("@o") && (!Native.GetWindowRectPublic(_mapHandle, out var now) || now != _mapWindowRect))
                throw new CommandError("stale_ref", "naksha banne ke baad window hili ya badli — naya 'map' lo, purane nishaan par click nahi karunga");
            return b;
        }
    }

    // ---------- Parat 1: Chromium accessibility jagana ----------
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
    private delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }

    public static int WakeChromium(IntPtr root)
    {
        var woke = 0;
        EnumChildWindows(root, (h, _) =>
        {
            if (BackgroundInput.ClassName(h) == "Chrome_RenderWidgetHostHWND")
            {
                // OBJID_CLIENT (-4) aur UiaRootObjectId (-25): dono se Chromium
                // samajhta hai ki screen-reader jaisa client hai, tree bana deta hai.
                SendMessageTimeout(h, 0x003D, IntPtr.Zero, (IntPtr)(-4), 0x0002, 300, out _);
                SendMessageTimeout(h, 0x003D, IntPtr.Zero, (IntPtr)(-25), 0x0002, 300, out _);
                woke++;
            }
            return true;
        }, IntPtr.Zero);
        return woke;
    }

    // ---------- Parat 2: Win32 child windows ----------
    public static List<Item> Win32Children(IntPtr root)
    {
        var items = new List<Item>();
        EnumChildWindows(root, (h, _) =>
        {
            if (items.Count >= 150 || !IsWindowVisible(h)) return true;
            var sb = new StringBuilder(256);
            GetWindowText(h, sb, sb.Capacity);
            var text = sb.ToString().Trim();
            var cls = BackgroundInput.ClassName(h);
            if (!GetWindowRect(h, out var r) || r.R - r.L < 4 || r.B - r.T < 4) return true;
            var kind = cls.ToLowerInvariant() switch
            {
                var c when c.Contains("button") => "button",
                var c when c.Contains("edit") || c.Contains("richedit") => "edit",
                var c when c.Contains("combo") => "combo",
                var c when c.Contains("list") => "list",
                var c when c.Contains("static") => "text",
                _ => "",
            };
            if (kind == "" && text.Length == 0) return true;
            items.Add(new Item("@w", kind == "" ? "window:" + cls : kind, text,
                Rectangle.FromLTRB(r.L, r.T, r.R, r.B)));
            return true;
        }, IntPtr.Zero);
        return items;
    }

    // ---------- Parat 3: OCR ----------
    public static JsonObject Map(IntPtr handle, bool useOcr = true)
    {
        var sw = Stopwatch.StartNew();
        var items = new List<Item>();
        var sources = new List<string>();

        var w32 = Win32Children(handle).Where(i => i.Text.Length > 0 || i.Kind == "edit").ToList();
        if (w32.Count > 0) { items.AddRange(w32); sources.Add("win32"); }

        var same = false;
        if (useOcr)
        {
            using var bmp = Native.PrintWindowBitmap(handle)
                ?? throw new CommandError("capture_failed", "window ki tasveer nahi bani (minimize ya protected?)");
            var hash = QuickHash(bmp);
            lock (Gate)
            {
                if (hash == _lastHash && handle == _lastHandle)
                {
                    same = true;
                    items.AddRange(_lastItems.Where(i => i.Ref.StartsWith("@o")));
                }
            }
            if (!same)
            {
                Native.GetWindowRectPublic(handle, out var origin);
                var ocr = Ocr(bmp, origin);
                lock (Gate) { _lastHash = hash; _lastHandle = handle; }
                items.AddRange(ocr);
            }
            sources.Add("ocr");
        }

        // Ref do: OCR wale @o, Win32 wale @w.
        var refs = new Dictionary<string, Rectangle>();
        var lines = new JsonArray();
        int o = 0, w = 0;
        var final = new List<Item>();
        foreach (var it in items.OrderBy(i => i.Bounds.Top / 8).ThenBy(i => i.Bounds.Left))
        {
            var r = it.Ref.StartsWith("@w") ? "@w" + (++w) : "@o" + (++o);
            refs[r] = it.Bounds;
            var cx = it.Bounds.Left + it.Bounds.Width / 2;
            var cy = it.Bounds.Top + it.Bounds.Height / 2;
            var label = it.Text.Length > 80 ? it.Text[..80] + "…" : it.Text;
            lines.Add($"{r} [{it.Kind}] \"{label}\" ({cx},{cy}) tap");
            final.Add(it with { Ref = r });
        }
        Native.GetWindowRectPublic(handle, out var wr);
        lock (Gate)
        {
            _refs = refs;
            _lastItems = final;
            _mapWindowRect = wr;
            _mapHandle = handle;
        }
        return new JsonObject
        {
            ["window"] = Native.WindowTitle(handle),
            ["source"] = string.Join("+", sources),
            ["unchanged"] = same,
            ["lines"] = lines,
            ["count"] = lines.Count,
            ["ms"] = sw.ElapsedMilliseconds,
            ["note"] = "@o/@w ref se tap karo (agent cursor, posted click). [box] = pass me alag rang ka dabba (button/field ho sakta hai) — andaaza hai, pakka nahi.",
        };
    }

    private static List<Item> Ocr(Bitmap bmp, Rectangle origin)
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages()
            ?? OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"))
            ?? throw new CommandError("ocr_unavailable", "Windows OCR bhasha pack nahi mila — Settings → Time & language → Language me English jodo");
        // OCR ki seema se bada ho to chhota karo; chhote text ke liye 2x bada.
        var scale = 1.0;
        var max = (double)OcrEngine.MaxImageDimension;
        if (bmp.Width < 900) scale = 2.0;
        if (bmp.Width * scale > max || bmp.Height * scale > max)
            scale = Math.Min(max / bmp.Width, max / bmp.Height);
        using var work = scale == 1.0 ? (Bitmap)bmp.Clone() : new Bitmap(bmp, (int)(bmp.Width * scale), (int)(bmp.Height * scale));
        var result = Task.Run(async () =>
        {
            var soft = await ToSoftwareBitmap(work);
            return await engine.RecognizeAsync(soft);
        }).GetAwaiter().GetResult();
        var bg = DominantColor(bmp);
        var items = new List<Item>();
        foreach (var line in result.Lines)
        {
            if (line.Words.Count == 0) continue;
            // Ek line me bade khaali gap = alag-alag cheezein (jaise "File  Edit  View").
            var groups = new List<List<OcrWord>> { new() };
            OcrWord? prev = null;
            foreach (var word in line.Words)
            {
                if (prev != null)
                {
                    var gap = word.BoundingRect.X - (prev.BoundingRect.X + prev.BoundingRect.Width);
                    if (gap > prev.BoundingRect.Height * 1.6) groups.Add(new());
                }
                groups[^1].Add(word);
                prev = word;
            }
            foreach (var g in groups)
            {
                var l = g.Min(x => x.BoundingRect.X); var t = g.Min(x => x.BoundingRect.Y);
                var r = g.Max(x => x.BoundingRect.X + x.BoundingRect.Width);
                var b = g.Max(x => x.BoundingRect.Y + x.BoundingRect.Height);
                var rect = Rectangle.FromLTRB(
                    origin.Left + (int)(l / scale), origin.Top + (int)(t / scale),
                    origin.Left + (int)Math.Ceiling(r / scale), origin.Top + (int)Math.Ceiling(b / scale));
                var local = new Rectangle(rect.Left - origin.Left, rect.Top - origin.Top, rect.Width, rect.Height);
                var kind = LooksBoxed(bmp, local, bg) ? "box" : "text";
                items.Add(new Item("@o", kind, string.Join(" ", g.Select(x => x.Text)), rect));
            }
        }
        return items;
    }

    private static async Task<SoftwareBitmap> ToSoftwareBitmap(Bitmap bmp)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        var ras = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(ms.ToArray());
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        ras.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(ras);
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
    }

    // Text ke chaaron taraf thodi jagah ka rang window ke aam rang se alag ho
    // to shayad button/field ka dabba hai.
    private static bool LooksBoxed(Bitmap bmp, Rectangle r, Color bg)
    {
        var pad = Math.Max(3, r.Height / 2);
        var pts = new[]
        {
            new Point(r.Left - pad, r.Top + r.Height / 2), new Point(r.Right + pad, r.Top + r.Height / 2),
            new Point(r.Left + r.Width / 2, r.Top - pad / 2), new Point(r.Left + r.Width / 2, r.Bottom + pad / 2),
        };
        var diff = 0;
        foreach (var p in pts)
        {
            if (p.X < 0 || p.Y < 0 || p.X >= bmp.Width || p.Y >= bmp.Height) continue;
            var c = bmp.GetPixel(p.X, p.Y);
            if (Math.Abs(c.R - bg.R) + Math.Abs(c.G - bg.G) + Math.Abs(c.B - bg.B) > 40) diff++;
        }
        return diff >= 3;
    }

    private static Color DominantColor(Bitmap bmp)
    {
        var counts = new Dictionary<int, int>();
        for (var x = 0; x < bmp.Width; x += Math.Max(1, bmp.Width / 40))
            for (var y = 0; y < bmp.Height; y += Math.Max(1, bmp.Height / 40))
            {
                var c = bmp.GetPixel(x, y);
                var key = (c.R / 16 << 8) | (c.G / 16 << 4) | (c.B / 16);
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        var k = counts.MaxBy(kv => kv.Value).Key;
        return Color.FromArgb(((k >> 8) & 15) * 16 + 8, ((k >> 4) & 15) * 16 + 8, (k & 15) * 16 + 8);
    }

    private static string QuickHash(Bitmap bmp)
    {
        var sb = new StringBuilder();
        sb.Append(bmp.Width).Append('x').Append(bmp.Height);
        for (var x = 0; x < bmp.Width; x += Math.Max(1, bmp.Width / 64))
            for (var y = 0; y < bmp.Height; y += Math.Max(1, bmp.Height / 48))
                sb.Append(bmp.GetPixel(x, y).ToArgb().ToString("x"));
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(sb.ToString())))[..16];
    }
}
