using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HarkDesktop;

// PC ki pehchan aur setting: %AppData%\HarkDesktop\config.json
// Secret DPAPI se bandha rehta hai (sirf isi Windows user ke liye khulta hai),
// saaf roop me kabhi file me nahi jata.
public sealed class Config
{
    public string DeviceId { get; set; } = "";
    public string SecretProtected { get; set; } = ""; // DPAPI base64
    public string Name { get; set; } = "";
    public string Relay { get; set; } = "https://relay.talonclip.com";
    public bool Paired { get; set; }
    public bool AllowShell { get; set; } // kachcha PowerShell/cmd: default BAND
    public bool AutoStart { get; set; } = true;
    public bool FloatVisible { get; set; } = true; // floating button dikhe ya nahi
    public int FloatX { get; set; } = -1;          // floating button ki jagah (-1 = default)
    public int FloatY { get; set; } = -1;
    public bool ReadOnly { get; set; }             // sirf-dekhna: control band
    public List<string> BlockedAgents { get; set; } = new();
    public bool PanelAuto { get; set; } = true;    // kaam shuru hote hi Live panel khud khule
    public int PanelX { get; set; } = -1;
    public int PanelY { get; set; } = -1;
    public List<string> AllowedFolders { get; set; } = new();

    public static string Dir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HarkDesktop");
    public static string FilePath => Path.Combine(Dir, "config.json");
    public static string LogPath => Path.Combine(Dir, "harkdesktop.log");

    public string Secret
    {
        get
        {
            if (string.IsNullOrEmpty(SecretProtected)) return "";
            try
            {
                var bytes = ProtectedData.Unprotect(
                    Convert.FromBase64String(SecretProtected), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(bytes);
            }
            catch { return ""; }
        }
        set
        {
            var bytes = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser);
            SecretProtected = Convert.ToBase64String(bytes);
        }
    }

    public static Config Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath));
                if (cfg != null && cfg.DeviceId.Length > 0) return cfg;
            }
        }
        catch { /* kharab file: nayi pehchan banegi */ }

        var fresh = new Config
        {
            DeviceId = "pc-" + Guid.NewGuid().ToString("N")[..16],
            Name = Environment.MachineName,
            AllowedFolders = new List<string>
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            },
        };
        fresh.Secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        fresh.Save();
        return fresh;
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this,
            new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, FilePath, true);
    }

    // Jodi todo: secret badal do, purani pehchan relay par bekaar ho jayegi.
    public void ResetPairing()
    {
        Paired = false;
        Secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        Save();
    }
}

public static class Log
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Config.Dir);
                File.AppendAllText(Config.LogPath,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch { /* log fail ho to app na ruke */ }
    }
}
