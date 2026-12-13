using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace HarkDesktop;

// Tray app: haalat hamesha dikhe, Pause ek click par, jodi-code saamne.
// Control chalu (command chal raha) ho to icon hara, Pause par laal,
// offline par bhoora. Chhupa kuch nahi.
public sealed class TrayApp : ApplicationContext
{
    private readonly Config _cfg;
    private readonly NotifyIcon _icon;
    private readonly MainForm _form;
    private RelayClient _relay = null!;
    private volatile bool _paused;
    private string _state = "offline";
    private readonly SynchronizationContext _ui;

    public TrayApp(Config cfg)
    {
        _cfg = cfg;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _form = new MainForm(cfg, this);
        _icon = new NotifyIcon
        {
            Icon = MakeIcon(Color.Gray),
            Visible = true,
            Text = "HarkDesktop",
            ContextMenuStrip = BuildMenu(),
        };
        _icon.DoubleClick += (_, _) => ShowForm();

        var handler = new CommandHandler(cfg, () => _paused, OnActivity);
        _relay = new RelayClient(cfg, handler, OnState);
        _relay.Start();
        ApplyAutoStart();
        if (!cfg.Paired) ShowForm();
    }

    public bool Paused => _paused;
    public string State => _state;
    public string? PairCode => _relay.PairCode;

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("HarkDesktop kholo", null, (_, _) => ShowForm());
        menu.Items.Add(new ToolStripSeparator());
        var pauseItem = new ToolStripMenuItem("Pause karo (Ctrl+Alt+P)");
        pauseItem.Click += (_, _) => TogglePause();
        menu.Items.Add(pauseItem);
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
        menu.Items.Add("Band karo", null, (_, _) =>
        {
            _icon.Visible = false;
            Application.Exit();
        });
        menu.Opening += (_, _) =>
            pauseItem.Text = _paused ? "Resume karo (Ctrl+Alt+P)" : "Pause karo (Ctrl+Alt+P)";
        return menu;
    }

    public void TogglePause()
    {
        _paused = !_paused;
        Log.Write(_paused ? "Pause CHALU" : "Pause band (Resume)");
        RefreshIcon();
        _form.RefreshState();
    }

    private void OnState(string state)
    {
        _state = state;
        _ui.Post(_ =>
        {
            RefreshIcon();
            _form.RefreshState();
        }, null);
    }

    private DateTime _activityUntil = DateTime.MinValue;

    private void OnActivity(string what)
    {
        _activityUntil = DateTime.UtcNow.AddSeconds(3);
        _ui.Post(_ =>
        {
            RefreshIcon();
            _form.NoteActivity(what);
            var timer = new System.Windows.Forms.Timer { Interval = 3200 };
            timer.Tick += (_, _) => { timer.Stop(); timer.Dispose(); RefreshIcon(); };
            timer.Start();
        }, null);
    }

    private void RefreshIcon()
    {
        var active = DateTime.UtcNow < _activityUntil;
        var color = _paused ? Color.Red
            : active ? Color.LimeGreen
            : _state == "paired" ? Color.DodgerBlue
            : _state == "pending" ? Color.Orange
            : Color.Gray;
        var old = _icon.Icon;
        _icon.Icon = MakeIcon(color);
        old?.Dispose();
        _icon.Text = _paused ? "HarkDesktop — Pause chalu"
            : active ? "HarkDesktop — agent kaam kar raha hai"
            : _state == "paired" ? "HarkDesktop — juda hua"
            : _state == "pending" ? "HarkDesktop — jodi-code ka intezaar"
            : "HarkDesktop — offline";
    }

    private static Icon MakeIcon(Color color)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var brush = new SolidBrush(color);
            g.FillEllipse(brush, 2, 2, 28, 28);
            using var font = new Font("Segoe UI", 16, FontStyle.Bold);
            g.DrawString("H", font, Brushes.White, 7, 4);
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

// Mukhya khidki: jodi-code, haalat, Pause, PowerShell toggle, record.
public sealed class MainForm : Form
{
    private readonly Config _cfg;
    private readonly TrayApp _tray;
    private readonly Label _status = new();
    private readonly Label _code = new();
    private readonly Label _activity = new();
    private readonly Button _pauseButton = new();
    private readonly CheckBox _shellBox = new();
    private readonly TextBox _nameBox = new();
    private readonly TextBox _relayBox = new();

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mod, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public MainForm(Config cfg, TrayApp tray)
    {
        _cfg = cfg;
        _tray = tray;
        Text = "HarkDesktop";
        Width = 460;
        Height = 520;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;

        var title = new Label
        {
            Text = "HarkDesktop — apna PC apne AI agent se jodo",
            Font = new Font("Segoe UI", 13, FontStyle.Bold),
            AutoSize = true, Left = 16, Top = 14,
        };
        _status.Left = 16; _status.Top = 48; _status.Width = 420;
        _status.Font = new Font("Segoe UI", 11);
        _code.Left = 16; _code.Top = 78; _code.Width = 420; _code.Height = 60;
        _code.Font = new Font("Consolas", 36, FontStyle.Bold);
        _code.TextAlign = ContentAlignment.MiddleCenter;

        var nameLabel = new Label { Text = "PC ka naam:", Left = 16, Top = 150, AutoSize = true };
        _nameBox.Left = 16; _nameBox.Top = 172; _nameBox.Width = 200;
        _nameBox.Text = cfg.Name;
        var relayLabel = new Label { Text = "Relay ka pata:", Left = 230, Top = 150, AutoSize = true };
        _relayBox.Left = 230; _relayBox.Top = 172; _relayBox.Width = 200;
        _relayBox.Text = cfg.Relay;
        var saveButton = new Button { Text = "Naam/relay save karo", Left = 16, Top = 202, Width = 180 };
        saveButton.Click += (_, _) =>
        {
            _cfg.Name = _nameBox.Text.Trim().Length > 0 ? _nameBox.Text.Trim() : _cfg.Name;
            _cfg.Relay = _relayBox.Text.Trim();
            _cfg.Save();
            MessageBox.Show("Save ho gaya. Relay badla ho to app band karke dobara kholo.",
                "HarkDesktop");
        };

        _pauseButton.Left = 16; _pauseButton.Top = 244; _pauseButton.Width = 200;
        _pauseButton.Height = 36;
        _pauseButton.Click += (_, _) => _tray.TogglePause();

        _shellBox.Text = "PowerShell/cmd ijazat (default band — ijazat matlab poora control)";
        _shellBox.Left = 16; _shellBox.Top = 292; _shellBox.Width = 420;
        _shellBox.Checked = cfg.AllowShell;
        _shellBox.CheckedChanged += (_, _) =>
        {
            _cfg.AllowShell = _shellBox.Checked;
            _cfg.Save();
            Log.Write($"PowerShell ijazat: {(_cfg.AllowShell ? "CHALU" : "BAND")}");
        };

        _activity.Left = 16; _activity.Top = 326; _activity.Width = 420; _activity.Height = 60;
        _activity.Text = "Aakhri kaam: —";

        var note = new Label
        {
            Text = "Suraksha: banking/password-manager par haath band hai. " +
                   "Password main kabhi type nahi karunga. Lock screen/UAC par kaam nahi hoga. " +
                   "Pause: tray menu ya Ctrl+Alt+P. Har command ka record log me rehta hai.",
            Left = 16, Top = 396, Width = 420, Height = 70,
        };

        Controls.AddRange(new Control[]
        {
            title, _status, _code, nameLabel, _nameBox, relayLabel, _relayBox,
            saveButton, _pauseButton, _shellBox, _activity, note,
        });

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
        _status.Text = _tray.Paused ? "Haalat: PAUSE chalu — agent ka haath band hai"
            : _tray.State switch
            {
                "paired" => $"Haalat: juda hua ({_cfg.Name})",
                "pending" => "Haalat: jodi-code agent ko batao, claim ka intezaar hai",
                _ => "Haalat: offline — relay tak nahi pahunche",
            };
        _code.Text = _tray.State == "pending" && _tray.PairCode != null
            ? _tray.PairCode
            : "";
        _pauseButton.Text = _tray.Paused ? "Resume karo" : "Pause karo";
        _shellBox.Checked = _cfg.AllowShell;
    }

    public void NoteActivity(string what)
    {
        if (InvokeRequired) { BeginInvoke(() => NoteActivity(what)); return; }
        _activity.Text = $"Aakhri kaam ({DateTime.Now:HH:mm:ss}): {what}";
    }
}
