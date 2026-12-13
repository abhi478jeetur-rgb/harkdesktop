using System.Drawing;
using System.Drawing.Drawing2D;

namespace HarkDesktop;

// Ek hi pehchan har jagah (main khidki, floating button, glow):
// gehra kaala canvas + ek hi neela accent. Koi bhaari asset nahi —
// sab custom drawing, system font (Segoe UI).
public static class Theme
{
    public static readonly Color Bg = Color.FromArgb(0x0B, 0x0E, 0x14);
    public static readonly Color Surface = Color.FromArgb(0x14, 0x19, 0x26);
    public static readonly Color Surface2 = Color.FromArgb(0x1B, 0x22, 0x33);
    public static readonly Color Border = Color.FromArgb(0x26, 0x30, 0x4A);
    public static readonly Color Text = Color.FromArgb(0xF2, 0xF5, 0xFA);
    public static readonly Color Muted = Color.FromArgb(0x93, 0xA0, 0xB8);
    public static readonly Color Accent = Color.FromArgb(0x2E, 0x7C, 0xF6);
    public static readonly Color AccentBright = Color.FromArgb(0x5E, 0xA1, 0xFF);
    public static readonly Color Success = Color.FromArgb(0x2F, 0xBF, 0x71);
    public static readonly Color Warning = Color.FromArgb(0xF5, 0xA5, 0x24);
    public static readonly Color Danger = Color.FromArgb(0xF0, 0x45, 0x3A);
    public static readonly Color Offline = Color.FromArgb(0x6B, 0x76, 0x86);

    public const int RadiusCard = 12;
    public const int RadiusControl = 8;

    public static Font Title => new("Segoe UI", 16, FontStyle.Bold);
    public static Font Subtitle => new("Segoe UI", 9.5f);
    public static Font Body => new("Segoe UI", 10);
    public static Font BodyBold => new("Segoe UI", 10, FontStyle.Bold);
    public static Font Small => new("Segoe UI", 9);
    public static Font Tiny => new("Segoe UI", 8.5f);
    public static Font Code => new("Consolas", 32, FontStyle.Bold);

    // Haalat ka rang: ek hi jagah, tray/floating/khidki sab yahi se.
    public static Color StateColor(string state, bool paused, bool working) =>
        paused ? Danger
        : working ? Success
        : state == "paired" ? Accent
        : state == "pending" ? Warning
        : Offline;

    public static GraphicsPath Rounded(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    // Tray/floating ke menu bhi isi theme me.
    public static ToolStripRenderer MenuRenderer => new DarkMenuRenderer();

    private sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColors()) { }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Text : Muted;
            base.OnRenderItemText(e);
        }
    }

    private sealed class DarkColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Surface;
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => Border;
        public override Color MenuItemSelected => Surface2;
        public override Color MenuItemSelectedGradientBegin => Surface2;
        public override Color MenuItemSelectedGradientEnd => Surface2;
        public override Color MenuItemPressedGradientBegin => Surface2;
        public override Color MenuItemPressedGradientEnd => Surface2;
        public override Color ImageMarginGradientBegin => Surface;
        public override Color ImageMarginGradientMiddle => Surface;
        public override Color ImageMarginGradientEnd => Surface;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Border;
        public override Color CheckBackground => Accent;
        public override Color CheckSelectedBackground => Accent;
        public override Color CheckPressedBackground => Accent;
    }
}

// Gol kone wala card: surface bhara, halki border.
public sealed class CardPanel : Panel
{
    public CardPanel()
    {
        BackColor = Theme.Bg;
        DoubleBuffered = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = Theme.Rounded(rect, Theme.RadiusCard);
        using var fill = new SolidBrush(Theme.Surface);
        e.Graphics.FillPath(fill, path);
        using var pen = new Pen(Theme.Border);
        e.Graphics.DrawPath(pen, path);
    }
}

// Gol kone wala button, theme rang ke saath. Fill badlo to haalat dikhe.
public sealed class RoundedButton : Button
{
    private bool _hover;
    private bool _down;

    public Color Fill { get; set; } = Theme.Accent;
    public Color FillHover { get; set; } = Theme.AccentBright;
    public Color TextColor { get; set; } = Color.White;
    public Color Outline { get; set; } = Color.Transparent;

    public RoundedButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        BackColor = Theme.Bg;
        Font = Theme.BodyBold;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);
        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = Theme.Rounded(rect, Theme.RadiusControl);
        var fill = !Enabled ? Theme.Surface2
            : _down ? ControlPaint.Dark(Fill, 0.08f)
            : _hover ? FillHover
            : Fill;
        using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
        var outline = Focused ? Theme.AccentBright : Outline;
        if (outline != Color.Transparent)
        {
            using var pen = new Pen(outline, Focused ? 2 : 1);
            g.DrawPath(pen, path);
        }
        TextRenderer.DrawText(g, Text, Font, rect,
            Enabled ? TextColor : Theme.Muted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
}
