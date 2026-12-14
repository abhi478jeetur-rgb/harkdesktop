using System.Drawing;
using System.Drawing.Drawing2D;

namespace HarkDesktop;

// Ek hi pehchan har jagah (main khidki, floating button, glow):
// gehra kaala canvas + ek hi neela accent. Koi bhaari asset nahi —
// sab custom drawing, system font (Segoe UI).
public static class Theme
{
    // Malik ki di hui UI-kit (2026-12-13): Espresso/Chestnut zameen,
    // Lemon accent, Pistachio/Tangerine/Raspberry haalat ke rang, Ivory text.
    public static readonly Color Bg = Color.FromArgb(0x24, 0x20, 0x20);        // Espresso se gehra
    public static readonly Color Surface = Color.FromArgb(0x31, 0x2C, 0x2C);   // Espresso #312C2C
    public static readonly Color Surface2 = Color.FromArgb(0x51, 0x4A, 0x4A);  // Chestnut #514A4A
    public static readonly Color Border = Color.FromArgb(0x45, 0x3E, 0x3E);
    public static readonly Color Text = Color.FromArgb(0xFF, 0xFF, 0xF5);      // Ivory
    public static readonly Color Muted = Color.FromArgb(0xB8, 0xAF, 0xA3);
    public static readonly Color Accent = Color.FromArgb(0xF5, 0xD8, 0x67);    // Lemon
    public static readonly Color AccentBright = Color.FromArgb(0xF9, 0xEB, 0xAD); // Air Lemon
    public static readonly Color Success = Color.FromArgb(0x9A, 0xAB, 0x63);   // Pistachio
    public static readonly Color Warning = Color.FromArgb(0xE4, 0x9B, 0x56);   // Tangerine
    public static readonly Color Danger = Color.FromArgb(0xE4, 0x80, 0x9A);    // Raspberry
    public static readonly Color Offline = Color.FromArgb(0x7A, 0x72, 0x6E);
    public static readonly Color Ink = Color.FromArgb(0x31, 0x2C, 0x2C);       // halke rang par text

    // Har agent ka apna rang (naam se pakka): glow, cursor, panel bindu.
    // v0.6.6: bright, clearly different colours (no red: red means Stop).
    // Slots go in order of first appearance, so agents never share a colour
    // until there are more than 8 of them.
    private static readonly Color[] AgentPalette =
    {
        Color.FromArgb(0x0A, 0x84, 0xFF), Color.FromArgb(0x30, 0xD1, 0x58),
        Color.FromArgb(0xFF, 0x9F, 0x0A), Color.FromArgb(0xBF, 0x5A, 0xF2),
        Color.FromArgb(0x40, 0xC8, 0xE0), Color.FromArgb(0xFF, 0xD6, 0x0A),
        Color.FromArgb(0xFF, 0x6B, 0xC1), Color.FromArgb(0x8E, 0x8C, 0xFF),
    };
    public static Color AgentColor(string? agent) =>
        string.IsNullOrWhiteSpace(agent) ? Accent : AgentPalette[AgentColors.Slot(agent, AgentPalette.Length)];
    // Abhi chal rahe agent ka rang — glow isi se rangta hai.
    public static Color GlowColor => AgentColor(Activity.Agent);

    // Bharti par padhne layak text: halki bharti par gehra, gehri par Ivory.
    public static Color OnFill(Color fill) =>
        (0.299 * fill.R + 0.587 * fill.G + 0.114 * fill.B) / 255 > 0.6 ? Ink : Text;

    // Live panel: gehra sheesha (dark glass) — malik ka chuna roop.
    // Sirf panel ke rang; H button aur baaki theme waisa hi.
    // v0.6.5: sach me gehra sheesha — upar halki roshni, neeche gehra,
    // card par agent ke rang ki jhalak. Purana flat kaala gaya.
    public static readonly Color PanelBg = Color.FromArgb(0x16, 0x16, 0x1E);
    public static readonly Color PanelBgTop = Color.FromArgb(0x34, 0x34, 0x42);
    public static readonly Color PanelBgBottom = Color.FromArgb(0x10, 0x10, 0x16);
    public static readonly Color PanelCard = Color.FromArgb(0x2E, 0x2E, 0x38);
    public static readonly Color PanelCard2 = Color.FromArgb(0x44, 0x44, 0x52);
    public static readonly Color PanelBorder = Color.FromArgb(0x5A, 0x5A, 0x6A);
    public static readonly Color PanelHi = Color.FromArgb(0x8E, 0x8E, 0xA8);

    // Do rang milaao: t=0 par a, t=1 par b.
    public static Color Blend(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t),
        (int)(a.B + (b.B - a.B) * t));
    public static readonly Color PanelText = Color.FromArgb(0xF5, 0xF5, 0xF7);
    public static readonly Color PanelMuted = Color.FromArgb(0x98, 0x98, 0x9F);
    public static readonly Color PanelAccent = Color.FromArgb(0x0A, 0x84, 0xFF);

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
