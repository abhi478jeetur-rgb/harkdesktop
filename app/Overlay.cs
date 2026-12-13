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
    private Color _tint;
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
        if (_bitmap == null || bounds != _bounds || _tint != Theme.GlowColor)
        {
            _bounds = bounds;
            _tint = Theme.GlowColor;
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
        var tint = Theme.GlowColor;
        const int depth = 34; // gehri, narm patti — blur jaisa ghulaav
        for (var i = depth - 1; i >= 0; i--)
        {
            var t = 1.0 - (double)i / depth;
            var alpha = (int)(Math.Pow(t, 2.4) * 170);
            var color = Color.FromArgb(alpha, tint);
            using var pen = new Pen(color, 1);
            g.DrawRectangle(pen, i, i, width - 1 - i * 2, height - 1 - i * 2);
        }
        // Sabse bahari rekha sabse saaf — yahi asal kinara hai.
        using var edge = new Pen(Color.FromArgb(220, ControlPaint.Light(tint, 0.4f)), 2);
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
                    SurroundColors = new[] { Theme.Surface },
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
                // Andar Lemon ka gol tikka, us par gehra H — door se pehchan.
                var inner = RectangleF.Inflate(body, -7, -7);
                using (var disc = new SolidBrush(_state == "offline" ? Theme.Surface2 : Theme.Accent))
                    g.FillEllipse(disc, inner);
                using var font = new Font("Segoe UI", 17, FontStyle.Bold);
                var color = _state == "offline" ? Theme.Muted : Theme.Ink;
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

// Jis window par agent kaam kar raha hai, uske chaaron taraf chalti neeli
// roshni (Muse ke tab-kinare jaisa) + upar chhoti goli "Hark kaam kar raha hai".
// Click-through. Halkaapan: bitmap ek baar (PArgb, premultiply ki zaroorat
// nahi), sirf kaam ke samay ~16fps, window hilne par jagah badalti hai.
public sealed class WindowGlow : LayeredForm
{
    private const int GlowMargin = 14;      // window ke bahar roshni ki chaudai
    private const int PillH = 24;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 62 };
    private IntPtr _target;
    private Rectangle _lastRect;
    private Bitmap? _bmp;
    private float _phase;
    private string _label = "Hark kaam kar raha hai";

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out Rect rect, int size);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);

    public WindowGlow() : base(clickThrough: true)
    {
        _timer.Tick += (_, _) => Frame();
    }

    public bool Active => _timer.Enabled;

    public bool Track(IntPtr hwnd, string label)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || Native.IsIconic(hwnd)) return false;
        _target = hwnd;
        _label = label;
        _lastRect = Rectangle.Empty;
        if (!_timer.Enabled) _timer.Start();
        Frame();
        return true;
    }

    public void Stop()
    {
        _timer.Stop();
        _target = IntPtr.Zero;
        Hide();
    }

    private static Rectangle WinBounds(IntPtr hwnd)
    {
        // DWM ki asli seema (Windows 10/11 ki adrishya parchhai ke bina).
        if (DwmGetWindowAttribute(hwnd, 9, out var r, Marshal.SizeOf<Rect>()) != 0)
            GetWindowRect(hwnd, out r);
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    private void Frame()
    {
        if (_target == IntPtr.Zero || !IsWindow(_target) || Native.IsIconic(_target))
        {
            Hide();
            return;
        }
        var win = WinBounds(_target);
        if (win.Width < 40 || win.Height < 40) { Hide(); return; }
        var outer = Rectangle.Inflate(win, GlowMargin, GlowMargin);
        outer.Y -= PillH / 2; outer.Height += PillH / 2;
        if (outer.Size != _lastRect.Size)
        {
            _bmp?.Dispose();
            _bmp = new Bitmap(outer.Width, outer.Height, PixelFormat.Format32bppPArgb);
        }
        _lastRect = outer;
        Location = outer.Location;
        Size = outer.Size;
        _phase = (_phase + 0.022f) % 1f;
        Draw(_bmp!, win.Width, win.Height);
        ShowNoActivate();
        Render(_bmp!, 255, premultiplied: true);
    }

    private void Draw(Bitmap bmp, int ww, int wh)
    {
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        var top = GlowMargin + PillH / 2;
        var frame = new Rectangle(GlowMargin, top, ww, wh);

        var tint = Theme.GlowColor;
        // Narm bahari roshni (blur jaisa): bahar dheere-dheere ghulti.
        for (var i = GlowMargin; i >= 1; i -= 1)
        {
            var t = 1f - (float)i / GlowMargin;
            var a = (int)(Math.Pow(t, 2.6) * 120);
            using var pen = new Pen(Color.FromArgb(a, tint), 2);
            using var p = Theme.Rounded(Rectangle.Inflate(frame, i, i), 10 + i);
            g.DrawPath(pen, p);
        }
        // Andar ki halki dhundh: kinare se 14px andar tak, kaam dhakta nahi.
        for (var i = 1; i <= 14; i++)
        {
            var a = (int)(Math.Pow(1f - i / 14f, 2.2) * 46);
            using var pen = new Pen(Color.FromArgb(a, tint), 1);
            using var p = Theme.Rounded(Rectangle.Inflate(frame, -i, -i), Math.Max(2, 9 - i / 2));
            g.DrawPath(pen, p);
        }

        // Chalti chamak: kinare par ghoomta ujla hissa (conic jaisa).
        using var edgePath = Theme.Rounded(frame, 9);
        var cx = frame.Left + frame.Width / 2f;
        var cy = frame.Top + frame.Height / 2f;
        var angle = _phase * 360f;
        using (var basePen = new Pen(Color.FromArgb(170, tint), 2.4f))
            g.DrawPath(basePen, edgePath);
        var span = Math.Max(frame.Width, frame.Height);
        using (var sweep = new LinearGradientBrush(
            new RectangleF(cx - span, cy - span, span * 2, span * 2),
            Color.FromArgb(0, tint), Color.FromArgb(255, ControlPaint.LightLight(tint)), angle))
        {
            var blend = new ColorBlend
            {
                Colors = new[]
                {
                    Color.FromArgb(0, tint),
                    Color.FromArgb(0, tint),
                    Color.FromArgb(255, ControlPaint.LightLight(tint)),
                    Color.FromArgb(0, tint),
                    Color.FromArgb(0, tint),
                },
                Positions = new[] { 0f, 0.42f, 0.5f, 0.58f, 1f },
            };
            sweep.InterpolationColors = blend;
            using var pen = new Pen(sweep, 3.2f);
            g.DrawPath(pen, edgePath);
        }

        // Upar beech me goli.
        using var font = new Font("Segoe UI Semibold", 8.5f);
        var text = _label;
        var tw = TextRenderer.MeasureText(text, font).Width;
        var pill = new Rectangle(GlowMargin + ww / 2 - (tw + 34) / 2, GlowMargin - 2, tw + 34, PillH);
        using (var pp = Theme.Rounded(pill, PillH / 2))
        {
            using var fill = new SolidBrush(Color.FromArgb(240, Theme.Bg));
            g.FillPath(fill, pp);
            using var pen = new Pen(Color.FromArgb(200, tint), 1.2f);
            g.DrawPath(pen, pp);
        }
        var pulse = (float)(0.5 + 0.5 * Math.Sin(_phase * Math.PI * 8));
        using (var dot = new SolidBrush(Color.FromArgb((int)(140 + 115 * pulse), tint)))
            g.FillEllipse(dot, pill.Left + 12, pill.Top + PillH / 2 - 4, 8, 8);
        // PArgb bitmap par TextRenderer (GDI) alpha bigaadta hai — GDI+ se likho.
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using var brush = new SolidBrush(Theme.Text);
        g.DrawString(text, font, brush, pill.Left + 24, pill.Top + 4);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _timer.Dispose(); _bmp?.Dispose(); }
        base.Dispose(disposing);
    }
}

// Agent ka apna cursor: neela teer jo insaan ki tarah chalta hai —
// halka mod (bezier), shuru dheere-beech tez-ant dheere (minimum-jerk),
// doori ke hisaab se samay (Fitts), kabhi-kabhi zara aage nikal kar
// waapas, aur halki kampan. Malik ka asli cursor kabhi nahi hilta.
// Click-through layered window; sirf chalte waqt dikhta hai.
public sealed class GhostCursor : LayeredForm
{
    private const int Box = 34;
    // Har agent ka apna cursor: apne rang ka teer + naam ki chhoti goli,
    // malik ke cursor se alag pehchaan.
    private readonly string _agent;
    private int _labelW;
    private Point _pos = new(-1, -1);
    private readonly System.Windows.Forms.Timer _hide = new() { Interval = 2500 };
    private readonly Random _rng = new();
    private Bitmap? _arrow;

    public GhostCursor(string agent = "") : base(clickThrough: true)
    {
        _agent = agent;
        if (agent.Length > 0)
        {
            using var f = new Font("Segoe UI Semibold", 8f);
            _labelW = TextRenderer.MeasureText(agent, f).Width + 14;
        }
        Size = new Size(Box + _labelW, Box);
        _hide.Tick += (_, _) => { _hide.Stop(); Hide(); };
    }

    public Point Position => _pos;

    // UI thread par chalao. Rukta hai jab tak cursor pahunch na jaye.
    public void GlideTo(Point target, int targetWidth = 24)
    {
        _hide.Stop();
        if (_pos.X < 0) _pos = new Point(target.X - 160, target.Y + 90);
        var path = HumanPath.Build(_pos, target, targetWidth, _rng);
        foreach (var (p, delayMs) in path)
        {
            Place(p);
            Application.DoEvents();
            if (delayMs > 0) Thread.Sleep(delayMs);
        }
        Place(target);
    }

    public void Press()
    {
        // Dabane ka chhota sanket: teer zara chhota, phir wapas.
        Draw(0.82f);
        Application.DoEvents();
        Thread.Sleep(_rng.Next(60, 120));
        Draw(1f);
        _hide.Start();
    }

    private void Place(Point p)
    {
        _pos = p;
        Location = new Point(p.X - 3, p.Y - 2);
        if (!Visible) ShowNoActivate();
        Draw(1f);
    }

    private void Draw(float scale)
    {
        _arrow?.Dispose();
        _arrow = new Bitmap(Box + _labelW, Box, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(_arrow))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            g.TranslateTransform(3, 2);
            g.ScaleTransform(scale, scale);
            var pts = new PointF[]
            {
                new(0, 0), new(0, 21), new(5.5f, 16), new(9.5f, 24.5f),
                new(13, 23), new(9, 14.5f), new(16, 14.5f),
            };
            using var shadow = new SolidBrush(Color.FromArgb(70, 0, 0, 0));
            g.TranslateTransform(1.5f, 1.5f);
            g.FillPolygon(shadow, pts);
            g.TranslateTransform(-1.5f, -1.5f);
            var col = _agent.Length > 0 ? Theme.AgentColor(_agent) : Theme.Accent;
            using var fill = new SolidBrush(col);
            g.FillPolygon(fill, pts);
            using var pen = new Pen(Color.White, 1.6f) { LineJoin = LineJoin.Round };
            g.DrawPolygon(pen, pts);
            if (_labelW > 0)
            {
                g.ResetTransform();
                var r = new Rectangle(Box - 6, 14, _labelW - 2, 16);
                using var lp = Theme.Rounded(r, 8);
                using var lb = new SolidBrush(col);
                g.FillPath(lb, lp);
                using var lf = new Font("Segoe UI Semibold", 8f);
                using var tb = new SolidBrush(Theme.OnFill(col));
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.DrawString(_agent, lf, tb, r.Left + 6, r.Top + 1);
            }
        }
        Render(_arrow, 255, premultiplied: true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _hide.Dispose(); _arrow?.Dispose(); }
        base.Dispose(disposing);
    }
}

// Insaan jaisa raasta: alag class taaki selftest bina window ke parkh sake.
public static class HumanPath
{
    public static List<(Point P, int DelayMs)> Build(Point from, Point to, int targetWidth, Random rng)
    {
        var list = new List<(Point, int)>();
        double dx = to.X - from.X, dy = to.Y - from.Y;
        var dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < 2) { list.Add((to, 0)); return list; }
        // Fitts: MT = a + b*log2(D/W + 1), halka lognormal pherbadal.
        var w = Math.Max(8, targetWidth);
        var mt = (90 + 130 * Math.Log2(dist / w + 1)) * Math.Exp(NextGaussian(rng) * 0.08);
        mt = Math.Clamp(mt, 120, 900);
        var steps = Math.Max(8, (int)(mt / 12));   // ~80 Hz
        // Bezier ke do control point: rekha ke lamb disha me halka jhukaav.
        double nx = -dy / dist, ny = dx / dist;
        var bow = (rng.NextDouble() * 0.24 - 0.12) * dist;
        var c1 = (X: from.X + dx * 0.3 + nx * bow, Y: from.Y + dy * 0.3 + ny * bow);
        var c2 = (X: from.X + dx * 0.7 + nx * bow * 0.6, Y: from.Y + dy * 0.7 + ny * bow * 0.6);
        // Lambi doori par kabhi-kabhi zara aage nikalna.
        var overshoot = dist > 250 && rng.NextDouble() < 0.35;
        var end = overshoot
            ? (X: to.X + dx / dist * rng.Next(6, 14), Y: to.Y + dy / dist * rng.Next(6, 14))
            : (X: (double)to.X, Y: (double)to.Y);
        var perStep = (int)Math.Round(mt / steps);
        for (var i = 1; i <= steps; i++)
        {
            var t = (double)i / steps;
            var s = t * t * t * (10 - 15 * t + 6 * t * t); // minimum-jerk
            var u = 1 - s;
            var x = u * u * u * from.X + 3 * u * u * s * c1.X + 3 * u * s * s * c2.X + s * s * s * end.X;
            var y = u * u * u * from.Y + 3 * u * u * s * c1.Y + 3 * u * s * s * c2.Y + s * s * s * end.Y;
            var tremor = (1 - s) * 0.8;
            x += NextGaussian(rng) * tremor;
            y += NextGaussian(rng) * tremor;
            list.Add((new Point((int)Math.Round(x), (int)Math.Round(y)), perStep));
        }
        if (overshoot)
            for (var i = 1; i <= 5; i++)
            {
                var t = i / 5.0;
                list.Add((new Point((int)Math.Round(end.X + (to.X - end.X) * t),
                    (int)Math.Round(end.Y + (to.Y - end.Y) * t)), 14));
            }
        list.Add((to, rng.Next(40, 90))); // dabane se pehle zara thehrna
        return list;
    }

    private static double NextGaussian(Random rng)
    {
        var u1 = 1.0 - rng.NextDouble();
        var u2 = rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }
}
