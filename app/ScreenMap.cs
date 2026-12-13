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
    public sealed record Checked(Rectangle Bounds, string Text, string Kind, string How);

    // Har agent ka apna naksha (ref): A ka "map" B ke @o3 ko na badle.
    private sealed class MapState
    {
        public Dictionary<string, Item> Refs = new();
        public Dictionary<string, byte[]> Prints = new();
        public Rectangle WindowRect;
        public IntPtr Handle;
        public DateTime At;
    }
    private static readonly PerAgent<MapState> States = new(() => new MapState());
    private static readonly object Gate = new();
    private static string _lastHash = "";
    private static IntPtr _lastHandle;
    private static List<Item> _lastItems = new();
    private static Dictionary<Rectangle, byte[]> _lastPrints = new();
    public static TimeSpan MaxAge = TimeSpan.FromSeconds(120);

    public static bool IsMapRef(string r) => r.StartsWith("@o") || r.StartsWith("@w");

    public static Rectangle Resolve(string r) => Verify(r, IntPtr.Zero).Bounds;

    // Click se pehle pakki jaanch. Andha click kabhi nahi:
    //  1) ref isi agent ke isi window ke naksha ka ho, naksha 2 min se purana na ho
    //  2) window hili/badli na ho
    //  3) OCR ref: us jagah ke pixel wahi hon, warna wahi jagah dobara OCR karke
    //     text mile. Kuch na mile to taaza naksha ke saath saaf error.
    public static Checked Verify(string r, IntPtr handle)
    {
        var st = States.Current;
        Item item; Rectangle mapRect; IntPtr mapHandle; DateTime at; byte[]? print;
        lock (Gate)
        {
            if (!st.Refs.TryGetValue(r, out item!))
                throw Stale(handle, $"{r} is agent ke taaza naksha me nahi hai — naya 'map' lo");
            mapRect = st.WindowRect; mapHandle = st.Handle; at = st.At;
            st.Prints.TryGetValue(r, out print);
        }
        if (handle != IntPtr.Zero && mapHandle != handle)
            throw Stale(handle, $"{r} dusri window ke naksha ka hai — is window ka 'map' lo");
        if (DateTime.UtcNow - at > MaxAge)
            throw Stale(mapHandle, $"{r} ka naksha {(int)(DateTime.UtcNow - at).TotalSeconds}s purana hai — taaza naksha neeche hai, usse tap karo");
        if (!Native.GetWindowRectPublic(mapHandle, out var now) || now != mapRect)
            throw Stale(mapHandle, "naksha banne ke baad window hili ya badli — purane nishaan par click nahi karunga; taaza naksha neeche hai");
        if (r.StartsWith("@w")) return new Checked(item.Bounds, item.Text, item.Kind, "win32-rect");
        using var bmp = Native.PrintWindowBitmap(mapHandle)
            ?? throw new CommandError("capture_failed", "jaanch ke liye window ki tasveer nahi bani — click nahi kiya");
        var local = new Rectangle(item.Bounds.Left - now.Left, item.Bounds.Top - now.Top, item.Bounds.Width, item.Bounds.Height);
        if (print != null && PrintDiff(print, Fingerprint(bmp, local)) < 18)
            return new Checked(item.Bounds, item.Text, item.Kind, "pixels-same");
        if (item.Kind == "icon?")
            throw Stale(mapHandle, $"{r} ek icon jaisa nishaan tha aur wahan ab kuch aur dikh raha hai — click nahi kiya");
        // Pixel badle (hover/rang): wahi jagah dobara padho.
        var area = Rectangle.Intersect(new Rectangle(0, 0, bmp.Width, bmp.Height), Rectangle.Inflate(local, 6, 4));
        string seen;
        try
        {
            using var crop = bmp.Clone(area, bmp.PixelFormat);
            seen = string.Join(" ", Ocr(crop, new Rectangle(now.Left + area.Left, now.Top + area.Top, area.Width, area.Height)).Select(i => i.Text));
        }
        catch (CommandError) { throw; }
        catch (Exception e) { throw new CommandError("ocr_failed", $"jaanch ka OCR nahi chala ({e.Message}) — click nahi kiya"); }
        var sim = OcrGrouping.Similarity(seen, item.Text);
        if (sim >= 0.7) return new Checked(item.Bounds, item.Text, item.Kind, $"ocr-recheck {sim:0.00}");
        throw Stale(mapHandle, $"{r} par ab \"{seen}\" dikh raha hai, naksha me \"{item.Text}\" tha — galat jagah click nahi karunga");
    }

    private static CommandError Stale(IntPtr handle, string msg)
    {
        JsonObject? fresh = null;
        if (handle != IntPtr.Zero)
        {
            try { fresh = new JsonObject { ["fresh_map"] = Map(handle) }; }
            catch (CommandError e) { fresh = new JsonObject { ["fresh_map_error"] = e.Message }; }
        }
        return new CommandError("stale_ref", msg, fresh);
    }

    // 16x8 dhoosar chhaap: jagah wahi dikh rahi hai ya nahi.
    public static byte[] Fingerprint(Bitmap bmp, Rectangle r)
    {
        var fp = new byte[128];
        for (var j = 0; j < 8; j++)
            for (var i = 0; i < 16; i++)
            {
                var x = Math.Clamp(r.Left + (int)((i + 0.5) * r.Width / 16.0), 0, bmp.Width - 1);
                var y = Math.Clamp(r.Top + (int)((j + 0.5) * r.Height / 8.0), 0, bmp.Height - 1);
                var c = bmp.GetPixel(x, y);
                fp[j * 16 + i] = (byte)((c.R * 299 + c.G * 587 + c.B * 114) / 1000);
            }
        return fp;
    }

    public static double PrintDiff(byte[] a, byte[] b) =>
        a.Length != b.Length ? 255 : a.Zip(b, (x, y) => Math.Abs(x - y)).Average();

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
        var prints = new Dictionary<Rectangle, byte[]>();

        var w32 = Win32Children(handle).Where(i => i.Text.Length > 0 || i.Kind == "edit").ToList();
        if (w32.Count > 0) { items.AddRange(w32); sources.Add("win32"); }

        var same = false;
        Native.GetWindowRectPublic(handle, out var origin);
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
                    prints = new Dictionary<Rectangle, byte[]>(_lastPrints);
                }
            }
            if (!same)
            {
                var ocr = Ocr(bmp, origin);
                foreach (var it in ocr)
                    prints[it.Bounds] = Fingerprint(bmp, new Rectangle(it.Bounds.Left - origin.Left, it.Bounds.Top - origin.Top, it.Bounds.Width, it.Bounds.Height));
                lock (Gate) { _lastHash = hash; _lastHandle = handle; _lastItems = ocr; _lastPrints = prints; }
                items.AddRange(ocr);
            }
            sources.Add("ocr");
        }

        // Ref do: OCR wale @o, Win32 wale @w. Is agent ke apne naksha me.
        var refs = new Dictionary<string, Item>();
        var refPrints = new Dictionary<string, byte[]>();
        var lines = new JsonArray();
        int o = 0, w = 0;
        foreach (var it in items.OrderBy(i => i.Bounds.Top / 8).ThenBy(i => i.Bounds.Left))
        {
            var r = it.Ref.StartsWith("@w") ? "@w" + (++w) : "@o" + (++o);
            refs[r] = it with { Ref = r };
            if (prints.TryGetValue(it.Bounds, out var fp)) refPrints[r] = fp;
            var cx = it.Bounds.Left + it.Bounds.Width / 2;
            var cy = it.Bounds.Top + it.Bounds.Height / 2;
            var label = it.Text.Length > 80 ? it.Text[..80] + "…" : it.Text;
            lines.Add($"{r} [{it.Kind}] \"{label}\" ({cx},{cy}){(it.Kind == "icon?" ? "" : " tap")}");
        }
        var st = States.Current;
        lock (Gate)
        {
            st.Refs = refs;
            st.Prints = refPrints;
            st.WindowRect = origin;
            st.Handle = handle;
            st.At = DateTime.UtcNow;
        }
        return new JsonObject
        {
            ["window"] = Native.WindowTitle(handle),
            ["source"] = string.Join("+", sources),
            ["unchanged"] = same,
            ["lines"] = lines,
            ["count"] = lines.Count,
            ["window_rect"] = $"{origin.X},{origin.Y} {origin.Width}x{origin.Height}",
            ["ms"] = sw.ElapsedMilliseconds,
            ["note"] = "@o/@w ref se tap karo — tap se pehle PC jagah dobara jaanchta hai (window hili/naksha purana/text badla to taaza naksha ke saath error). [box] = dabba (button/field) ka andaaza; [icon?] = icon jaisa nishaan, tap nahi.",
        };
    }

    // Poori window: chhota text 2x bada, gehri theme par ulte rang ka doosra
    // pass (OCR halke rang par gehra text behtar padhta hai), dono jode.
    private static List<Item> Ocr(Bitmap bmp, Rectangle origin)
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages()
            ?? OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"))
            ?? throw new CommandError("ocr_unavailable", "Windows OCR bhasha pack nahi mila — Settings → Time & language → Language me English jodo");
        var bg = DominantColor(bmp);
        var dark = (bg.R * 299 + bg.G * 587 + bg.B * 114) / 1000 < 110;
        var first = OcrPass(engine, bmp, origin, bg, invert: dark);
        var second = OcrPass(engine, bmp, origin, bg, invert: !dark);
        var merged = OcrGrouping.Merge(first, second);
        return merged.Select(g => new Item("@o", g.Kind, g.Text, g.Box)).ToList();
    }

    private static List<OcrGrouping.Group> OcrPass(OcrEngine engine, Bitmap bmp, Rectangle origin, Color bg, bool invert)
    {
        var scale = 1.0;
        var max = (double)OcrEngine.MaxImageDimension;
        if (bmp.Width < 1400) scale = 2.0;
        if (bmp.Width * scale > max || bmp.Height * scale > max)
            scale = Math.Min(max / bmp.Width, max / bmp.Height);
        using var work = new Bitmap(Math.Max(1, (int)(bmp.Width * scale)), Math.Max(1, (int)(bmp.Height * scale)));
        using (var g = Graphics.FromImage(work))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            if (invert)
            {
                using var attrs = new ImageAttributes();
                attrs.SetColorMatrix(new ColorMatrix(new[]
                {
                    new float[] { -0.299f, -0.299f, -0.299f, 0, 0 },
                    new float[] { -0.587f, -0.587f, -0.587f, 0, 0 },
                    new float[] { -0.114f, -0.114f, -0.114f, 0, 0 },
                    new float[] { 0, 0, 0, 1, 0 },
                    new float[] { 1, 1, 1, 0, 1 },
                }));
                g.DrawImage(bmp, new Rectangle(0, 0, work.Width, work.Height), 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, attrs);
            }
            else g.DrawImage(bmp, 0, 0, work.Width, work.Height);
        }
        var result = Task.Run(async () =>
        {
            var soft = await ToSoftwareBitmap(work);
            return await engine.RecognizeAsync(soft);
        }).GetAwaiter().GetResult();
        var groups = new List<OcrGrouping.Group>();
        foreach (var line in result.Lines)
        {
            if (line.Words.Count == 0) continue;
            var words = line.Words.Select(word =>
            {
                var r = word.BoundingRect;
                var rect = Rectangle.FromLTRB(
                    origin.Left + (int)(r.X / scale), origin.Top + (int)(r.Y / scale),
                    origin.Left + (int)Math.Ceiling((r.X + r.Width) / scale), origin.Top + (int)Math.Ceiling((r.Y + r.Height) / scale));
                var local = new Rectangle(rect.Left - origin.Left, rect.Top - origin.Top, rect.Width, rect.Height);
                return new OcrGrouping.Word(word.Text, rect, LooksBoxed(bmp, local, bg));
            }).ToList();
            groups.AddRange(OcrGrouping.GroupLine(words));
        }
        return groups;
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
