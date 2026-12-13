using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace HarkDesktop;

// Screen ke upar dikhne wali halki parat: neela glow kinara, click
// nishaan, floating button. Teeno layered window hain (per-pixel alpha),
// isliye kinare saaf ghulte hain. Halkaapan ka niyam: koi lagatar
// drawing nahi — glow ka bitmap ek baar banta hai, pulse me sirf
// alpha badalta hai; timer sirf kaam ke samay chalte hain.
public abstract class LayeredForm : Form
{
    private const int WsExLayered = 0x00080000;
    private const int WsExTransparent = 0x00000020;
    private const int WsExTopmost = 0x00000008;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private readonly bool _clickThrough;

    protected LayeredForm(bool clickThrough)
    {
        _clickThrough = clickThrough;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExLayered | WsExTopmost | WsExToolWindow | WsExNoActivate;
            if (_clickThrough) cp.ExStyle |= WsExTransparent;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    [StructLayout(LayoutKind.Sequential)]
    private struct Point32 { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BlendFunction
    {
        public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
    }

    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst,
        ref Point32 pptDst, ref Point32 psize, IntPtr hdcSrc, ref Point32 pptSrc,
        int crKey, ref BlendFunction pblend, int dwFlags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y,
        int cx, int cy, uint flags);

    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoMove = 0x0002, SwpNoSize = 0x0001, SwpNoActivate = 0x0010;

    // Bitmap ko is window par chipkao. Window ka aakar bitmap jaisa
    // hona chahiye; jagah pehle Location se tay karo.
    protected void Render(Bitmap bitmap, byte alpha = 255, bool premultiplied = false)
    {
        if (!IsHandleCreated) return;
        if (!premultiplied) Premultiply(bitmap);
        var screenDc = CreateCompatibleDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        var hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
        var old = SelectObject(memDc, hBitmap);
        try
        {
            var dst = new Point32 { X = Left, Y = Top };
            var size = new Point32 { X = bitmap.Width, Y = bitmap.Height };
            var src = new Point32 { X = 0, Y = 0 };
            var blend = new BlendFunction
            {
                BlendOp = 0,          // AC_SRC_OVER
                BlendFlags = 0,
                SourceConstantAlpha = alpha,
                AlphaFormat = 1,      // AC_SRC_ALPHA
            };
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc,
                ref src, 0, ref blend, 2); // ULW_ALPHA
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(hBitmap);
            DeleteDC(memDc);
            DeleteDC(screenDc);
        }
    }

    // UpdateLayeredWindow premultiplied alpha maangta hai; GDI+ seedha
    // alpha deta hai. Ek baar rangon ko alpha se guna kar do.
    protected static void Premultiply(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadWrite,
            PixelFormat.Format32bppArgb);
        try
        {
            var bytes = Math.Abs(data.Stride) * bitmap.Height;
            var buffer = new byte[bytes];
            Marshal.Copy(data.Scan0, buffer, 0, bytes);
            for (var i = 0; i < bytes; i += 4)
            {
                var a = buffer[i + 3];
                if (a == 255 || a == 0) continue;
                buffer[i] = (byte)(buffer[i] * a / 255);
                buffer[i + 1] = (byte)(buffer[i + 1] * a / 255);
                buffer[i + 2] = (byte)(buffer[i + 2] * a / 255);
            }
            Marshal.Copy(buffer, 0, data.Scan0, bytes);
        }
        finally { bitmap.UnlockBits(data); }
    }

    public void ShowNoActivate()
    {
        if (!Visible) Show();
        SetWindowPos(Handle, HwndTopmost, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoActivate);
    }
}

// Agent kaam kar raha ho to screen ke chaaron kinaare neeli roshni.
// Click-through hai — kaam me adchan kabhi nahi.
public sealed class GlowForm : LayeredForm
{
    private Bitmap? _bitmap;
    private Rectangle _bounds;
    private readonly System.Windows.Forms.Timer _pulse = new() { Interval = 110 };
    private double _phase;

    public GlowForm() : base(clickThrough: true)
    {
        _pulse.Tick += (_, _) =>
        {
            _phase += 0.35;
            var alpha = (byte)(205 + 50 * Math.Sin(_phase)); // dheema saans jaisa pulse
            // Bitmap pehle se premultiplied hai; pulse me sirf alpha badalta
            // hai, drawing dobara nahi hoti — isliye halka hai.
            if (_bitmap != null) Render(_bitmap, alpha, premultiplied: true);
        };
    }

    public void ShowGlow()
    {
        var bounds = SystemInformation.VirtualScreen;
        if (_bitmap == null || bounds != _bounds)
        {
            _bounds = bounds;
            _bitmap?.Dispose();
            _bitmap = DrawGlow(bounds.Width, bounds.Height);
            Premultiply(_bitmap); // ek hi baar; pulse me dobara nahi
        }
        Location = bounds.Location;
        Size = bounds.Size;
        ShowNoActivate();
        _phase = 0;
        Render(_bitmap, 255, premultiplied: true);
        _pulse.Start();
    }

    public void HideGlow()
    {
        _pulse.Stop();
        Hide();
    }

    private static Bitmap DrawGlow(int width, int height)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        // Kinare se andar ghulti hui patti: bahar tez, andar halki.
        const int depth = 16;
        for (var i = depth - 1; i >= 0; i--)
        {
            var t = 1.0 - (double)i / depth;
            var alpha = (int)(Math.Pow(t, 1.7) * 190);
            var color = Color.FromArgb(alpha, Theme.Accent);
            using var pen = new Pen(color, 1);
            g.DrawRectangle(pen, i, i, width - 1 - i * 2, height - 1 - i * 2);
        }
        // Sabse bahari rekha sabse saaf — yahi asal kinara hai.
        using var edge = new Pen(Color.FromArgb(235, Theme.AccentBright), 2);
        g.DrawRectangle(edge, 1, 1, width - 3, height - 3);
        return bmp;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _pulse.Dispose(); _bitmap?.Dispose(); }
        base.Dispose(disposing);
    }
}

// Jahan agent click/type kare wahan kuch pal ka gol nishaan (ripple).
public sealed class MarkerForm : LayeredForm
{
    private const int Box = 96;
    private const int Frames = 16;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 34 };
    private int _frame;
    private bool _typing;

    public MarkerForm() : base(clickThrough: true)
    {
        Size = new Size(Box, Box);
        _timer.Tick += (_, _) =>
        {
            _frame++;
            if (_frame >= Frames) { _timer.Stop(); Hide(); return; }
            Draw();
        };
    }

    public void ShowAt(int x, int y, bool typing)
    {
        _typing = typing;
        _frame = 0;
        Location = new Point(x - Box / 2, y - Box / 2);
        ShowNoActivate();
        Draw();
        _timer.Start();
    }

    private void Draw()
    {
        var t = (double)_frame / Frames;
        using var bmp = new Bitmap(Box, Box, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            var center = Box / 2f;
            var color = _typing ? Theme.AccentBright : Theme.Accent;
            var radius = 7 + 30 * t;
            var alpha = (int)((1 - t) * 235);
            using (var pen = new Pen(Color.FromArgb(alpha, color), 3))
                g.DrawEllipse(pen, center - (float)radius, center - (float)radius,
                    (float)radius * 2, (float)radius * 2);
            var dotAlpha = (int)((1 - t * 0.6) * 230);
            using var dot = new SolidBrush(Color.FromArgb(dotAlpha, color));
            g.FillEllipse(dot, center - 3.5f, center - 3.5f, 7, 7);
        }
        Render(bmp);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}

// Kuch nishaan ek saath aa sakte hain (batch) — chhota pool.
public sealed class MarkerPool
{
    private readonly MarkerForm[] _forms = new MarkerForm[4];
    private int _next;

    public MarkerPool()
    {
        for (var i = 0; i < _forms.Length; i++) _forms[i] = new MarkerForm();
    }

    public void Show(int x, int y, bool typing)
    {
        var form = _forms[_next];
        _next = (_next + 1) % _forms.Length;
        form.ShowAt(x, y, typing);
    }
}

// Hamesha-upar tairta gol button: haalat rang se, click = Pause on/off,
// ghaseet kar jagah badlo (yaad rehti hai), right-click = menu.
public sealed class FloatingButton : LayeredForm
{
    private const int Box = 64;
    private readonly Action _onClick;
    private readonly Action<Point> _onMoved;
    private readonly ToolTip _tip = new();
    private readonly System.Windows.Forms.Timer _pulse = new() { Interval = 460 };
    private string _state = "offline";
    private bool _paused;
    private bool _working;
    private bool _pulseHigh = true;

    private bool _mouseDown;
    private bool _dragged;
    private Point _downAt;
    private Point _offset;

    public FloatingButton(Action onClick, Action<Point> onMoved,
        ContextMenuStrip menu) : base(clickThrough: false)
    {
        _onClick = onClick;
        _onMoved = onMoved;
        ContextMenuStrip = menu;
        Size = new Size(Box, Box);
        Cursor = Cursors.Hand;
        _pulse.Tick += (_, _) => { _pulseHigh = !_pulseHigh; Draw(); };
    }

    public void SetState(string state, bool paused, bool working, string tip)
    {
        var changed = state != _state || paused != _paused || working != _working;
        _state = state;
        _paused = paused;
        _working = working;
        _tip.SetToolTip(this, tip);
        if (working && !paused)
        {
            if (!_pulse.Enabled) { _pulseHigh = true; _pulse.Start(); }
        }
        else
        {
            _pulse.Stop();
            _pulseHigh = true;
        }
        if (changed && Visible) Draw();
    }

    public void ShowAt(Point location)
    {
        Location = Clamp(location);
        ShowNoActivate();
        Draw();
    }

    private static Point Clamp(Point p)
    {
        var vs = SystemInformation.VirtualScreen;
        return new Point(
            Math.Clamp(p.X, vs.Left, Math.Max(vs.Left, vs.Right - Box)),
            Math.Clamp(p.Y, vs.Top, Math.Max(vs.Top, vs.Bottom - Box)));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _mouseDown = true;
        _dragged = false;
        _downAt = Cursor.Position;
        _offset = new Point(Cursor.Position.X - Left, Cursor.Position.Y - Top);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_mouseDown) return;
        var now = Cursor.Position;
        if (!_dragged && Math.Abs(now.X - _downAt.X) + Math.Abs(now.Y - _downAt.Y) < 6)
            return;
        _dragged = true;
        Location = Clamp(new Point(now.X - _offset.X, now.Y - _offset.Y));
        Draw(); // layered window jagah badalne par dobara chipkana padta hai
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || !_mouseDown) return;
        _mouseDown = false;
        if (_dragged) _onMoved(Location);
        else _onClick();
    }

    private void Draw()
    {
        if (!Visible) return;
        using var bmp = new Bitmap(Box, Box, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            // Halki parchhai.
            for (var i = 3; i >= 1; i--)
            {
                using var shadow = new SolidBrush(Color.FromArgb(28, Color.Black));
                g.FillEllipse(shadow, 6 - i, 8 - i, Box - 12 + i * 2, Box - 12 + i * 2);
            }
            var body = new RectangleF(6, 5, Box - 12, Box - 12);
            using (var path = new GraphicsPath())
            {
                path.AddEllipse(body);
                using var gradient = new PathGradientBrush(path)
                {
                    CenterColor = Theme.Surface2,
                    SurroundColors = new[] { Theme.Bg },
                };
                g.FillPath(gradient, path);
            }
            var ring = Theme.StateColor(_state, _paused, _working);
            var ringAlpha = _working && !_paused && !_pulseHigh ? 120 : 255;
            using (var pen = new Pen(Color.FromArgb(ringAlpha, ring), 2.5f))
                g.DrawEllipse(pen, body.X + 1, body.Y + 1, body.Width - 2, body.Height - 2);

            if (_paused)
            {
                // Pause ke do khade dande.
                using var bar = new SolidBrush(Theme.Text);
                var cy = Box / 2f;
                g.FillRectangle(bar, Box / 2f - 8, cy - 9, 5.5f, 18);
                g.FillRectangle(bar, Box / 2f + 2.5f, cy - 9, 5.5f, 18);
            }
            else
            {
                using var font = new Font("Segoe UI", 19, FontStyle.Bold);
                var color = _state == "offline" ? Theme.Muted : Theme.Text;
                TextRenderer.DrawText(g, "H", font,
                    new Rectangle(0, 0, Box, Box), color,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }
        Render(bmp);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _pulse.Dispose(); _tip.Dispose(); }
        base.Dispose(disposing);
    }
}
