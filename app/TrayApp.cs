using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace HarkDesktop;

// Tray app: haalat hamesha dikhe, Pause ek click par, jodi-code saamne.
// Agent kaam kare to screen kinaare neela glow + floating button chamke;
// Pause par laal, offline par bhoora. Chhupa kuch nahi.
public sealed class TrayApp : ApplicationContext
{
    private readonly Config _cfg;
    private readonly NotifyIcon _icon;
    private readonly MainForm _form;
    private readonly Dictionary<string, WindowGlow> _glows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StopButton> _stops = new(StringComparer.OrdinalIgnoreCase);
    private string? _toastUrl;
    private readonly Dictionary<string, GhostCursor> _ghosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AgentBadge> _badges = new(StringComparer.OrdinalIgnoreCase);
    private readonly CursorHint _hint = new();
    private FullscreenPill? _fsPill;
    private TakeoverHook? _takeover;
    private readonly System.Windows.Forms.Timer _agentTimer = new() { Interval = 300 };
    private SelfUpdater.Release? _pendingRelease;
    private readonly ActivityPanel _panel;
    private readonly MarkerPool _markers = new();
    private readonly FloatingButton _floating;
    private RelayClient _relay = null!;
    private volatile bool _paused;
    private string _state = "offline";
    private readonly SynchronizationContext _ui;
    private int _activeCount;                 // chal rahe command (batch samet)
    private bool _panelUserClosed;            // malik ne H/× se band kiya: khud wapas NA khule
    private System.Windows.Forms.Timer? _tailTimer; // kaam khatm ke 1.5s baad glow band

    public TrayApp(Config cfg)
    {
        _cfg = cfg;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _form = new MainForm(cfg, this);
        _panel = new ActivityPanel(() => Working, () => _paused, TogglePause);
        _panel.Moved = pos => { _cfg.PanelX = pos.X; _cfg.PanelY = pos.Y; _cfg.Save(); };
        _panel.ReadOnlyState = () => _cfg.ReadOnly;
        _panel.ToggleReadOnly = () =>
        {
            _cfg.ReadOnly = !_cfg.ReadOnly;
            _cfg.Save();
            Log.Write($"sirf-dekhna: {(_cfg.ReadOnly ? "CHALU" : "BAND")}");
        };
        _panel.UpdateClicked = () => _ = UpdateFromPanel();
        _panel.Minimized = () => { _panelUserClosed = true; if (!_floating.Visible) SetFloatingVisible(true); };
        _panel.Closed = () =>
        {
            _panelUserClosed = true;
            if (!_floating.Visible) SetFloatingVisible(true);
            _icon?.ShowBalloonTip(3500, "HarkDesktop", "Panel band hua, kaam background me chal raha hai. H button par click = panel wapas.", ToolTipIcon.Info);
        };
        _panel.OpenFolder = () =>
        {
            Directory.CreateDirectory(PathGuard.DefaultInbox);
            System.Diagnostics.Process.Start("explorer.exe", PathGuard.DefaultInbox);
        };
        _panel.OpenLog = () => System.Diagnostics.Process.Start("explorer.exe", Config.Dir);
        _panel.BlockedList = () => _cfg.BlockedAgents.ToList();
        _panel.UnblockAll = () => { _cfg.BlockedAgents.Clear(); _cfg.Save(); };
        // Ijazat ka sawaal aaye to panel saamne (bina focus chhine) + awaaz-rahit khabar.
        Permission.Changed += () => _ui.Post(_ =>
        {
            if (Permission.Pending != null)
            {
                ShowPanel(auto: true);
                var q = Permission.Pending?.Question; if (q != null) _icon?.ShowBalloonTip(4000, "HarkDesktop — ijazat chahiye", q, ToolTipIcon.Warning);
            }
            RefreshVisuals();
        }, null);
        // Target window badle to roshni wahin chali jaye.
        Activity.Changed += () => _ui.Post(_ => { if (Working) UpdateGlow(); }, null);
        _icon = new NotifyIcon
        {
            Icon = MakeIcon(Theme.Offline),
            Visible = true,
            Text = "HarkDesktop",
            ContextMenuStrip = BuildMenu(),
        };
        _icon.DoubleClick += (_, _) => ShowForm();

        _floating = new FloatingButton(
            onClick: () =>
            {
                // H dabakar band kiya to band hi rahe — agent kaam shuru
                // kare tab bhi khud na khule. Dobara H click = wapas.
                if (_panel.Visible) { _panelUserClosed = true; _panel.Hide(); }
                else ShowPanel();
            },
            onMoved: pos => { _cfg.FloatX = pos.X; _cfg.FloatY = pos.Y; _cfg.Save(); },
            menu: BuildFloatingMenu());

        var handler = new CommandHandler(cfg, () => _paused, OnActivity,
            onCommandStart: OnCommandStart,
            onCommandEnd: OnCommandEnd,
            onMarker: (x, y, typing) => _ui.Post(_ => _markers.Show(x, y, typing), null));
        // Agent cursor: UI thread par chalta hai, command tab tak rukta hai.
        // Har agent ka apna cursor (apne rang + naam ke saath).
        handler.OnGlide = (p, w) =>
        {
            var agent = Agents.Current;
            _ui.Send(_ => { var gc = GhostFor(agent); gc.GlideTo(p, w); gc.Press(); }, null);
        };
        handler.OnNotify = (text, bad) => _ui.Post(_ =>
            _icon.ShowBalloonTip(5000, bad ? "HarkDesktop — agent atka" : "HarkDesktop", text,
                bad ? ToolTipIcon.Warning : ToolTipIcon.Info), null);
        // Agent ki khabar (notify command): Windows notification, click par URL.
        handler.OnToast = (title, text, url) => _ui.Post(_ =>
        {
            _toastUrl = url;
            _icon.ShowBalloonTip(8000, title, text, ToolTipIcon.Info);
        }, null);
        _icon.BalloonTipClicked += (_, _) =>
        {
            if (_toastUrl is { Length: > 0 } u)
            {
                _toastUrl = null;
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u) { UseShellExecute = true }); }
                catch (Exception e) { Log.Write($"notification URL nahi khula: {e.Message}"); }
            }
        };
        _ = CheckUpdateQuiet();
        // Malik click kare/tab hilaaye to agent nahi rukta — rukna sirf gol
        // Stop button se. Hook sirf malik ke input ka samay likhta hai.
        _takeover = new TakeoverHook(_ => { });
        _fsPill = new FullscreenPill(TogglePause);
        Own(_panel); Own(_floating); Own(_hint); Own(_fsPill);
        _agentTimer.Tick += (_, _) => UpdateAgentOverlays();
        _agentTimer.Start();
        _relay = new RelayClient(cfg, handler, OnState);
        _relay.Start();
        DirectServer.Start(cfg, handler); // band ho to kuch nahi karta
        ApplyAutoStart();
        RefreshVisuals();
        if (_cfg.FloatVisible) _floating.ShowAt(FloatHome());
        if (!cfg.Paired) ShowForm();
    }

    // HarkDesktop ki apni khidkiyaan: agent inhe kabhi click/type nahi karta.
    private static void Own(Form f)
    {
        void Add() { lock (CommandHandler.OwnWindows) CommandHandler.OwnWindows.Add(f.Handle); }
        if (f.IsHandleCreated) Add(); else f.HandleCreated += (_, _) => Add();
    }

    private GhostCursor GhostFor(string agent)
    {
        if (!_ghosts.TryGetValue(agent, out var g))
        {
            _ghosts[agent] = g = new GhostCursor(agent);
            Own(g);
        }
        return g;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);

    // Har 300 ms (halka): agent badge khidki ke upar, cursor ke paas sanket,
    // full screen me upar goli. Koi agent nahi to sab chhupa.
    private void UpdateAgentOverlays()
    {
        try
        {
            var recent = Agents.Active(1);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in recent)
            {
                var h = (IntPtr)a.TargetHandle;
                if (h == IntPtr.Zero || !IsWindowVisible(h) || Native.IsIconic(h) || CommandHandler.IsOwnWindow(h)) continue;
                if (!Native.GetWindowRectPublic(h, out var r) || r.Width < 60) continue;
                if (!_badges.TryGetValue(a.Name, out var badge))
                {
                    _badges[a.Name] = badge = new AgentBadge(a.Name);
                    Own(badge);
                }
                badge.Place(r, a.Paused, a.Doing);
                if (!_glows.TryGetValue(a.Name, out var glow))
                {
                    _glows[a.Name] = glow = new WindowGlow();
                    Own(glow);
                }
                if (!_stops.TryGetValue(a.Name, out var stop))
                {
                    _stops[a.Name] = stop = new StopButton(a.Name);
                    Own(stop);
                }
                // Kinara AUR laal Stop button sirf saamne/front khidki par:
                // tab saamne khula na ho to dono gayab (malik ki screenshot
                // se pakka — background tab par ghera+Stop dikh raha tha).
                if (!IsFront(h)) { glow.Stop(); stop.HideButton(); }
                else
                {
                    if (a.Paused) glow.Stop();
                    else glow.Track(h, $"{a.Name} kaam kar raha hai", Theme.AgentColor(a.Name));
                    stop.Place(r, a.Paused);
                }
                seen.Add(a.Name);
            }
            foreach (var (name, badge) in _badges)
                if (!seen.Contains(name) && badge.Visible) badge.Hide();
            foreach (var (name, glow) in _glows)
                if (!seen.Contains(name)) glow.Stop();
            foreach (var (name, stop) in _stops)
                if (!seen.Contains(name)) stop.HideButton();

            var cur = Cursor.Position;
            var top = GetAncestor(WindowFromPoint(cur), 2);
            var holder = top == IntPtr.Zero || CommandHandler.IsOwnWindow(top) ? null : AgentGuard.BlockedAgent(top);
            if (holder != null) _hint.ShowFor(holder, cur);
            else _hint.HideHint();

            var fg = Native.GetForegroundWindow();
            var working = recent.Count > 0 && (Working || recent.Any(a => a.Paused));
            if (working && fg != IntPtr.Zero && !CommandHandler.IsOwnWindow(fg) && Native.GetWindowRectPublic(fg, out var fr))
            {
                var scr = Screen.FromHandle(fg).Bounds;
                if (fr.Contains(scr)) { _fsPill!.ShowOn(scr, recent.Count, _paused); return; }
            }
            if (_fsPill!.Visible) _fsPill.Hide();
        }
        catch (Exception e) { Log.Write($"agent overlay: {e.Message}"); }
    }

    public bool Paused => _paused;
    public string State => _state;
    public string? PairCode => _relay.PairCode;
    public bool Working => _activeCount > 0;

    private Point FloatHome()
    {
        if (_cfg.FloatX >= 0 && _cfg.FloatY >= 0)
            return new Point(_cfg.FloatX, _cfg.FloatY);
        var area = Screen.PrimaryScreen!.WorkingArea;
        return new Point(area.Right - 84, area.Bottom - 84);
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip { Renderer = Theme.MenuRenderer };
        menu.Items.Add("HarkDesktop kholo", null, (_, _) => ShowForm());
        menu.Items.Add("Live panel dikhao", null, (_, _) => ShowPanel());
        menu.Items.Add(new ToolStripSeparator());
        var pauseItem = new ToolStripMenuItem("Pause karo (Ctrl+Alt+P)");
        pauseItem.Click += (_, _) => TogglePause();
        menu.Items.Add(pauseItem);
        var floatItem = new ToolStripMenuItem("Floating button dikhao")
        {
            Checked = _cfg.FloatVisible,
            CheckOnClick = true,
        };
        floatItem.Click += (_, _) => SetFloatingVisible(floatItem.Checked);
        menu.Items.Add(floatItem);
        var shellItem = new ToolStripMenuItem("PowerShell ijazat")
        {
            Checked = _cfg.AllowShell,
            CheckOnClick = true,
        };
        shellItem.Click += (_, _) =>
        {
            _cfg.AllowShell = shellItem.Checked;
            _cfg.Save();
            Log.Write($"PowerShell ijazat: {(_cfg.AllowShell ? "CHALU" : "BAND")}");
            _form.RefreshState();
        };
        menu.Items.Add(shellItem);
        var autoItem = new ToolStripMenuItem("Login par chalu karo")
        {
            Checked = _cfg.AutoStart,
            CheckOnClick = true,
        };
        autoItem.Click += (_, _) =>
        {
            _cfg.AutoStart = autoItem.Checked;
            _cfg.Save();
            ApplyAutoStart();
        };
        menu.Items.Add(autoItem);
        var panelAuto = new ToolStripMenuItem("Kaam par Live panel khud kholo")
        {
            Checked = _cfg.PanelAuto,
            CheckOnClick = true,
        };
        panelAuto.Click += (_, _) => { _cfg.PanelAuto = panelAuto.Checked; _cfg.Save(); };
        menu.Items.Add(panelAuto);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Update check karo", null, async (_, _) =>
            await UpdateChecker.CheckAsync(manual: true));
        menu.Items.Add("Record (log) kholo", null, (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    Config.LogPath) { UseShellExecute = true });
            }
            catch { }
        });
        menu.Items.Add("Jodi todo", null, (_, _) =>
        {
            if (MessageBox.Show(
                    "Jodi todne se agent ka haath band ho jayega aur naya code banega. Pakka?",
                    "HarkDesktop", MessageBoxButtons.YesNo, MessageBoxIcon.Warning)
                == DialogResult.Yes)
            {
                _cfg.ResetPairing();
                _relay.Restart();
                ShowForm();
            }
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Band karo", null, (_, _) => ExitApp());
        menu.Opening += (_, _) =>
        {
            pauseItem.Text = _paused ? "Resume karo (Ctrl+Alt+P)" : "Pause karo (Ctrl+Alt+P)";
            floatItem.Checked = _cfg.FloatVisible;
            shellItem.Checked = _cfg.AllowShell;
        };
        return menu;
    }

    // Floating button ka right-click menu: Pause, khidki, update, band.
    private ContextMenuStrip BuildFloatingMenu()
    {
        var menu = new ContextMenuStrip { Renderer = Theme.MenuRenderer };
        var pauseItem = new ToolStripMenuItem("Pause karo");
        pauseItem.Click += (_, _) => TogglePause();
        menu.Items.Add(pauseItem);
        menu.Items.Add("HarkDesktop khidki kholo", null, (_, _) => ShowForm());
        menu.Items.Add("Live panel dikhao", null, (_, _) => ShowPanel());
        menu.Items.Add("Update check karo", null, async (_, _) =>
            await UpdateChecker.CheckAsync(manual: true));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Floating button chhupao", null, (_, _) => SetFloatingVisible(false));
        menu.Items.Add("Band karo", null, (_, _) => ExitApp());
        menu.Opening += (_, _) =>
            pauseItem.Text = _paused ? "Resume karo" : "Pause karo";
        return menu;
    }

    private void SetFloatingVisible(bool visible)
    {
        _cfg.FloatVisible = visible;
        _cfg.Save();
        if (visible) _floating.ShowAt(FloatHome());
        else _floating.Hide();
    }

    private void ExitApp()
    {
        _icon.Visible = false;
        Application.Exit();
    }

    public void TogglePause()
    {
        _paused = !_paused;
        Log.Write(_paused ? "Pause CHALU" : "Pause band (Resume)");
        RefreshVisuals();
    }

    private void OnState(string state)
    {
        _state = state;
        _ui.Post(_ => RefreshVisuals(), null);
    }

    private void OnActivity(string what) =>
        _ui.Post(_ => _form.NoteActivity(what), null);

    private void OnCommandStart(string cmd)
    {
        Interlocked.Increment(ref _activeCount);
        _ui.Post(_ =>
        {
            _tailTimer?.Stop();
            UpdateGlow();
            if (_cfg.PanelAuto && !_panel.Visible) ShowPanel(auto: true);
            RefreshVisuals();
        }, null);
    }

    private void OnCommandEnd(string cmd)
    {
        if (Interlocked.Decrement(ref _activeCount) > 0) return;
        _ui.Post(_ =>
        {
            // Glow turant nahi bujhta: 1.5 second ruk kar, taaki
            // lagataar commandon ke beech jhapki na mare.
            _tailTimer?.Stop();
            _tailTimer?.Dispose();
            _tailTimer = new System.Windows.Forms.Timer { Interval = 1500 };
            _tailTimer.Tick += (_, _) =>
            {
                _tailTimer?.Stop();
                if (_activeCount == 0)
                {
                    foreach (var glow in _glows.Values) glow.Stop();
                    RefreshVisuals();
                }
            };
            _tailTimer.Start();
            RefreshVisuals();
        }, null);
    }

    // Kinara sirf kaam wali khidki par, us agent ke rang me — poori screen
    // par kabhi nahi. Asli jagah UpdateAgentOverlays har agent ke liye
    // pakki karta hai; ye turant wala rasta hai command shuru hote hi.
    // Khidki saamne hai kya: foreground wahi ho ya usi ke andar ka hissa.
    private static bool IsFront(IntPtr h)
    {
        var fg = Native.GetForegroundWindow();
        return fg != IntPtr.Zero && (fg == h || GetAncestor(fg, 2) == h);
    }

    private void UpdateGlow()
    {
        var agent = Activity.Agent;
        if (agent.Length == 0 || Activity.TargetHandle == IntPtr.Zero) return;
        if (!_glows.TryGetValue(agent, out var glow))
        {
            _glows[agent] = glow = new WindowGlow();
            Own(glow);
        }
        // Background khidki par kinara nahi (malik ka niyam).
        if (!IsFront(Activity.TargetHandle)) { glow.Stop(); return; }
        glow.Track(Activity.TargetHandle, $"{agent} kaam kar raha hai", Theme.AgentColor(agent));
    }

    private async Task CheckUpdateQuiet()
    {
        try
        {
            await Task.Delay(8000);
            var rel = await SelfUpdater.LatestAsync();
            if (rel != null && SelfUpdater.IsNewer(rel.Version, Program.Version))
            {
                _pendingRelease = rel;
                _ui.Post(_ => { _panel.UpdateText = $"Naya {rel.Tag} — Update karo"; _panel.Invalidate(); }, null);
            }
        }
        catch (Exception e) { Log.Write($"update check (chup): {e.Message}"); }
    }

    // Panel ka Update button: pehle check, naya ho to ek click me install.
    private async Task UpdateFromPanel()
    {
        void Say(string t) => _ui.Post(_ => { _panel.UpdateText = t; _panel.Invalidate(); }, null);
        try
        {
            if (_pendingRelease == null)
            {
                Say("Dekh raha hai…");
                var rel = await SelfUpdater.LatestAsync();
                if (rel == null || !SelfUpdater.IsNewer(rel.Version, Program.Version))
                {
                    Say("Sabse naya hai ✓");
                    return;
                }
                _pendingRelease = rel;
                Say($"Naya {rel.Tag} — Update karo");
                return;
            }
            if (Working) { Say("Kaam chal raha — baad me"); return; }
            await SelfUpdater.InstallAsync(_pendingRelease, new Progress<string>(Say));
        }
        catch (Exception e)
        {
            Log.Write($"update fail: {e.Message}");
            Say("Update nahi hua — log dekho");
        }
    }

    // auto=true: agent/ijazat ki wajah se khulna — malik ne band kiya ho
    // to bilkul na khule. Malik khud khole (H/menu) to nishan saaf.
    public void ShowPanel(bool auto = false)
    {
        if (auto && _panelUserClosed) return;
        if (!auto) _panelUserClosed = false;
        Point? saved = _cfg.PanelX >= 0 ? new Point(_cfg.PanelX, _cfg.PanelY) : null;
        _panel.ShowAt(saved);
    }

    private void RefreshVisuals()
    {
        var working = Working;
        var color = Theme.StateColor(_state, _paused, working);
        var old = _icon.Icon;
        _icon.Icon = MakeIcon(color);
        old?.Dispose();
        _icon.Text = _paused ? "HarkDesktop — Pause chalu"
            : working ? "HarkDesktop — agent kaam kar raha hai"
            : _state == "paired" ? "HarkDesktop — juda hua"
            : _state == "pending" ? "HarkDesktop — jodi-code ka intezaar"
            : "HarkDesktop — offline";
        _floating.SetState(_state, _paused, working,
            _paused ? "HarkDesktop — Pause chalu (click = Resume)"
            : working ? "HarkDesktop — agent kaam kar raha hai (click = Pause)"
            : _state == "paired" ? "HarkDesktop — juda hua (click = Pause)"
            : _state == "pending" ? "HarkDesktop — jodi-code ka intezaar"
            : "HarkDesktop — offline");
        _panel.SetWorking(working && !_paused);
        _panel.Invalidate();
        _form.RefreshState();
    }

    internal static Icon MakeIcon(Color color)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var brush = new SolidBrush(Theme.Bg);
            g.FillEllipse(brush, 1, 1, 30, 30);
            using var pen = new Pen(color, 2.5f);
            g.DrawEllipse(pen, 2, 2, 28, 28);
            using var font = new Font("Segoe UI", 15, FontStyle.Bold);
            TextRenderer.DrawText(g, "H", font, new Rectangle(0, 0, 32, 32),
                Theme.Text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }

    public void ShowForm()
    {
        _form.RefreshState();
        _form.Show();
        _form.WindowState = FormWindowState.Normal;
        _form.Activate();
    }

    private void ApplyAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key == null) return;
            if (_cfg.AutoStart)
                key.SetValue("HarkDesktop", $"\"{Environment.ProcessPath}\"");
            else
                key.DeleteValue("HarkDesktop", throwOnMissingValue: false);
        }
        catch (Exception e) { Log.Write($"autostart fail: {e.Message}"); }
    }
}

// Mukhya khidki: haalat, jodi-code + Copy, Pause, PowerShell toggle, record.
// Theme: gehra kaala canvas, ek neela accent, gol kone wale card.
public sealed class MainForm : Form
{
    private readonly Config _cfg;
    private readonly TrayApp _tray;
    private readonly Label _statusDot = new();
    private readonly Label _status = new();
    private readonly Label _code = new();
    private readonly RoundedButton _copyButton = new();
    private readonly Label _activity = new();
    private readonly RoundedButton _pauseButton = new();
    private readonly CheckBox _shellBox = new();
    private readonly TextBox _nameBox = new();
    private readonly TextBox _relayBox = new();
    private readonly System.Windows.Forms.Timer _skeleton = new() { Interval = 550 };
    private int _dots;

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mod, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public MainForm(Config cfg, TrayApp tray)
    {
        _cfg = cfg;
        _tray = tray;
        Text = "HarkDesktop";
        Width = 472;
        Height = 644;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.Body;
        Icon = TrayApp.MakeIcon(Theme.Accent);

        const int pad = 20;
        const int width = 412; // 472 - pad*2 - border hisaab

        var title = new Label
        {
            Text = "HarkDesktop",
            Font = Theme.Title, ForeColor = Theme.Text,
            AutoSize = true, Left = pad, Top = 16, BackColor = Theme.Bg,
        };
        var version = new Label
        {
            Text = "v" + Program.Version,
            Font = Theme.Small, ForeColor = Theme.Muted,
            AutoSize = true, Left = pad + width - 44, Top = 24, BackColor = Theme.Bg,
        };
        var subtitle = new Label
        {
            Text = "Apna PC apne AI agent se jodo",
            Font = Theme.Subtitle, ForeColor = Theme.Muted,
            AutoSize = true, Left = pad, Top = 48, BackColor = Theme.Bg,
        };
        var guideButton = new RoundedButton
        {
            Text = "Setup guide",
            Left = pad + width - 112, Top = 42, Width = 112, Height = 30,
            Fill = Theme.Surface, FillHover = Theme.Surface2,
            Outline = Theme.Border, TextColor = Theme.AccentBright,
            Font = Theme.Small,
        };
        guideButton.Click += (_, _) => new SetupGuideForm().ShowDialog(this);

        // Haalat card
        var statusCard = new CardPanel { Left = pad, Top = 78, Width = width, Height = 52 };
        _statusDot.Left = 16; _statusDot.Top = 19; _statusDot.Width = 14; _statusDot.Height = 14;
        _statusDot.BackColor = Theme.Surface;
        _statusDot.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(
                Theme.StateColor(_tray.State, _tray.Paused, _tray.Working));
            e.Graphics.FillEllipse(brush, 1, 1, 12, 12);
        };
        _status.Left = 40; _status.Top = 14; _status.Width = width - 52; _status.Height = 24;
        _status.Font = Theme.BodyBold; _status.ForeColor = Theme.Text;
        _status.BackColor = Theme.Surface;
        statusCard.Controls.AddRange(new Control[] { _statusDot, _status });

        // Jodi-code card
        var codeCard = new CardPanel { Left = pad, Top = 142, Width = width, Height = 104 };
        var codeLabel = new Label
        {
            Text = "J O D I - C O D E",
            Font = Theme.Tiny, ForeColor = Theme.Muted,
            AutoSize = true, Left = 16, Top = 12, BackColor = Theme.Surface,
        };
        _code.Left = 16; _code.Top = 32; _code.Width = 262; _code.Height = 58;
        _code.Font = Theme.Code; _code.ForeColor = Theme.Text;
        _code.BackColor = Theme.Surface;
        _code.TextAlign = ContentAlignment.MiddleLeft;
        _copyButton.Text = "Copy karo";
        _copyButton.Left = width - 118; _copyButton.Top = 40;
        _copyButton.Width = 102; _copyButton.Height = 40;
        _copyButton.BackColor = Theme.Surface;
        _copyButton.Click += (_, _) =>
        {
            var code = _tray.PairCode;
            if (string.IsNullOrEmpty(code)) return;
            try
            {
                Clipboard.SetText(code);
                _copyButton.Text = "Copy ho gaya";
                var reset = new System.Windows.Forms.Timer { Interval = 1600 };
                reset.Tick += (_, _) =>
                {
                    reset.Stop(); reset.Dispose();
                    _copyButton.Text = "Copy karo";
                };
                reset.Start();
            }
            catch { /* clipboard kabhi kabhi band milta hai */ }
        };
        codeCard.Controls.AddRange(new Control[] { codeLabel, _code, _copyButton });

        // Naam / relay card
        var setupCard = new CardPanel { Left = pad, Top = 258, Width = width, Height = 118 };
        var nameLabel = FieldLabel("PC ka naam", 16, 12);
        _nameBox.Left = 16; _nameBox.Top = 36; _nameBox.Width = 182;
        StyleTextBox(_nameBox);
        _nameBox.Text = cfg.Name;
        var relayLabel = FieldLabel("Relay ka pata", 214, 12);
        _relayBox.Left = 214; _relayBox.Top = 36; _relayBox.Width = 182;
        StyleTextBox(_relayBox);
        _relayBox.Text = cfg.Relay;
        var saveButton = new RoundedButton
        {
            Text = "Naam / relay save karo",
            Left = 16, Top = 72, Width = 200, Height = 34,
            Fill = Theme.Surface2, FillHover = Theme.Border,
            Outline = Theme.Border, BackColor = Theme.Surface,
            Font = Theme.Body,
        };
        saveButton.Click += (_, _) =>
        {
            _cfg.Name = _nameBox.Text.Trim().Length > 0 ? _nameBox.Text.Trim() : _cfg.Name;
            _cfg.Relay = _relayBox.Text.Trim();
            _cfg.Save();
            MessageBox.Show("Save ho gaya. Relay badla ho to app band karke dobara kholo.",
                "HarkDesktop");
        };
        setupCard.Controls.AddRange(new Control[]
            { nameLabel, _nameBox, relayLabel, _relayBox, saveButton });

        // Pause — sabse bada button, haalat ke hisaab se rang.
        _pauseButton.Left = pad; _pauseButton.Top = 388;
        _pauseButton.Width = width; _pauseButton.Height = 46;
        _pauseButton.Font = new Font("Segoe UI", 11, FontStyle.Bold);
        _pauseButton.Click += (_, _) => _tray.TogglePause();

        // Shell toggle card
        var shellCard = new CardPanel { Left = pad, Top = 446, Width = width, Height = 64 };
        _shellBox.Text = "PowerShell / cmd ijazat";
        _shellBox.Left = 16; _shellBox.Top = 10; _shellBox.Width = width - 32;
        _shellBox.Font = Theme.BodyBold; _shellBox.ForeColor = Theme.Text;
        _shellBox.BackColor = Theme.Surface;
        _shellBox.Checked = cfg.AllowShell;
        _shellBox.CheckedChanged += (_, _) =>
        {
            _cfg.AllowShell = _shellBox.Checked;
            _cfg.Save();
            Log.Write($"PowerShell ijazat: {(_cfg.AllowShell ? "CHALU" : "BAND")}");
        };
        var shellNote = new Label
        {
            Text = "Default band. Ijazat matlab agent ko poora control — kaam ho to band kar do.",
            Font = Theme.Small, ForeColor = Theme.Muted,
            Left = 16, Top = 36, Width = width - 32, Height = 20,
            BackColor = Theme.Surface,
        };
        shellCard.Controls.AddRange(new Control[] { _shellBox, shellNote });

        _activity.Left = pad; _activity.Top = 522; _activity.Width = width; _activity.Height = 22;
        _activity.Font = Theme.Small; _activity.ForeColor = Theme.Muted;
        _activity.BackColor = Theme.Bg;
        _activity.Text = "Aakhri kaam: —";
        _activity.AutoEllipsis = true;

        var note = new Label
        {
            Text = "Banking / password-manager par haath band hai. Password main kabhi type " +
                   "nahi karunga. Pause: floating button, tray menu ya Ctrl+Alt+P. " +
                   "Har command ka record log me rehta hai.",
            Font = Theme.Tiny, ForeColor = Theme.Muted,
            Left = pad, Top = 546, Width = width, Height = 40,
            BackColor = Theme.Bg,
        };

        Controls.AddRange(new Control[]
        {
            title, version, subtitle, guideButton, statusCard, codeCard, setupCard,
            _pauseButton, shellCard, _activity, note,
        });

        // Judav ke intezaar me halka skeleton: bindu badhte-ghatte hain.
        // Sirf tab chalta hai jab khidki dikh rahi ho aur jodi pakki na ho.
        _skeleton.Tick += (_, _) =>
        {
            _dots = (_dots + 1) % 4;
            RefreshState();
        };
        VisibleChanged += (_, _) => UpdateSkeleton();

        // Band karne par tray me chhupo, app chalta rahe.
        FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
        };
    }

    private static Label FieldLabel(string text, int left, int top) => new()
    {
        Text = text, Font = Theme.Small, ForeColor = Theme.Muted,
        AutoSize = true, Left = left, Top = top, BackColor = Theme.Surface,
    };

    private static void StyleTextBox(TextBox box)
    {
        box.BackColor = Theme.Surface2;
        box.ForeColor = Theme.Text;
        box.BorderStyle = BorderStyle.FixedSingle;
        box.Font = Theme.Body;
    }

    private void UpdateSkeleton()
    {
        var waiting = Visible && !_tray.Paused && _tray.State != "paired";
        if (waiting && !_skeleton.Enabled) _skeleton.Start();
        if (!waiting && _skeleton.Enabled) _skeleton.Stop();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RegisterHotKey(Handle, 1, 0x0002 | 0x0001, 0x50); // Ctrl+Alt+P
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        UnregisterHotKey(Handle, 1);
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312) _tray.TogglePause(); // WM_HOTKEY
        base.WndProc(ref m);
    }

    public void RefreshState()
    {
        if (InvokeRequired) { BeginInvoke(RefreshState); return; }
        var dots = new string('.', _dots);
        _status.Text = _tray.Paused ? "Pause chalu — agent ka haath band hai"
            : _tray.Working ? "Agent kaam kar raha hai"
            : _tray.State switch
            {
                "paired" => $"Juda hua — {_cfg.Name}",
                "pending" => $"Jodi-code agent ko batao{dots}",
                _ => $"Relay se jud raha hai{dots}",
            };
        _statusDot.Invalidate();
        var showCode = _tray.State == "pending" && _tray.PairCode != null;
        _code.Text = showCode ? _tray.PairCode! : "------";
        _code.ForeColor = showCode ? Theme.Text : Theme.Offline;
        _copyButton.Enabled = showCode;
        _pauseButton.Text = _tray.Paused ? "Resume karo" : "Pause karo";
        _pauseButton.Fill = _tray.Paused ? Theme.Success : Theme.Accent;
        _pauseButton.FillHover = _tray.Paused
            ? ControlPaint.Light(Theme.Success, 0.15f) : Theme.AccentBright;
        _pauseButton.Invalidate();
        _shellBox.Checked = _cfg.AllowShell;
        UpdateSkeleton();
    }

    public void NoteActivity(string what)
    {
        if (InvokeRequired) { BeginInvoke(() => NoteActivity(what)); return; }
        _activity.Text = $"Aakhri kaam ({DateTime.Now:HH:mm:ss}): {what}";
    }
}

// App ke andar chhota setup guide: insaan ko kadam yahi dikh jayein,
// bahar dhundna na pade.
public sealed class SetupGuideForm : Form
{
    public SetupGuideForm()
    {
        Text = "HarkDesktop — setup guide";
        Width = 520;
        Height = 560;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.Body;
        Icon = TrayApp.MakeIcon(Theme.Accent);

        var text = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Left = 20, Top = 16, Width = 464, Height = 440,
            BackColor = Theme.Surface,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 10),
            Text =
                "SETUP — 5 KADAM\r\n\r\n" +
                "1. Relay ka pata dalo\r\n" +
                "   Mukhya khidki me \"Relay ka pata\" me apne relay ka pata " +
                "likho (jaise https://harkphone-relay.<account>.workers.dev) " +
                "aur \"Naam / relay save karo\" dabao. Relay tumhara apna hona " +
                "chahiye — kisi aur ke relay par apna PC kabhi mat jodo. " +
                "Relay banana agent ka kaam hai (repo ki SKILL.md me poora tareeka hai).\r\n\r\n" +
                "2. Jodi-code agent ko batao\r\n" +
                "   Khidki me 6-ank ka code dikhega. \"Copy karo\" dabakar code " +
                "agent ko bhej do. Code 10 minute chalta hai, ek hi baar.\r\n\r\n" +
                "3. Jaanch karo\r\n" +
                "   Agent claim kare to haalat \"Juda hua\" ho jayegi aur " +
                "floating button neela ho jayega. Agent kaam kare to screen " +
                "kinaare neela glow dikhega aur jahan click/type hoga wahan " +
                "gol nishaan banega.\r\n\r\n" +
                "4. PowerShell ijazat (sirf zaroorat par)\r\n" +
                "   Default band hai. Agent ko command chalana ho tabhi chalu " +
                "karo, kaam ho jaye to band kar do. Ijazat matlab poora control.\r\n\r\n" +
                "5. Pause hamesha haath me hai\r\n" +
                "   Floating button par click, tray menu, ya Ctrl+Alt+P — " +
                "agent ka haath turant ruk jata hai. Button ghaseet kar " +
                "apni jagah rakh sakte ho; right-click par menu khulta hai.\r\n\r\n" +
                "SURAKSHA\r\n" +
                "• Banking / password-manager par agent ka haath band hai.\r\n" +
                "• Password, OTP khud bharo — agent se type mat karwao.\r\n" +
                "• PC lock/so jaye to judav ruk jata hai; lock agent nahi khol sakta.\r\n" +
                "• UAC (admin ijazat) wali khidki par haan/na tumhe khud karna hoga.\r\n" +
                "• Jodi todni ho to tray menu me \"Jodi todo\" hai — naya code banega.\r\n\r\n" +
                "ADCHAN AAYE TO\r\n" +
                "• \"Relay se jud raha hai\" atka rahe: relay pata galat hai ya " +
                "internet band hai. Pata parkho, app band karke dobara kholo.\r\n" +
                "• Code kaam na kare: 10 minute beet gaye honge. App dobara " +
                "kholo, naya code agent ko turant batao.\r\n" +
                "• SmartScreen chetaavni: file isi repo ke release se hai to " +
                "\"More info\" → \"Run anyway\".",
        };
        text.Select(0, 0);

        var close = new RoundedButton
        {
            Text = "Samajh gaya",
            Left = 20, Top = 468, Width = 464, Height = 42,
        };
        close.Click += (_, _) => Close();

        Controls.AddRange(new Control[] { text, close });
        AcceptButton = close;
    }
}
