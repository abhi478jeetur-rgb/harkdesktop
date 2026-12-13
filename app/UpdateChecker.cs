using System.Diagnostics;
using System.Text.Json.Nodes;

namespace HarkDesktop;

// Tray se "Update check karo": GitHub release dekho, naya ho to
// download page kholo. (Velopack auto-update charan 2 me aayega.)
public static class UpdateChecker
{
    private const string Repo = "abhi478jeetur-rgb/harkdesktop";

    public static async Task CheckAsync(bool manual)
    {
        try
        {
            using var http = new HttpClient();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("HarkDesktop/" + Program.Version);
            var text = await http.GetStringAsync(
                $"https://api.github.com/repos/{Repo}/releases/latest");
            var json = JsonNode.Parse(text) as JsonObject;
            var tag = json?["tag_name"]?.GetValue<string>() ?? "";
            var latest = tag.TrimStart('v');
            if (Version.TryParse(latest, out var latestVersion)
                && Version.TryParse(Program.Version, out var current)
                && latestVersion > current)
            {
                var jawab = MessageBox.Show(
                    $"Naya version {tag} aa gaya hai (abhi {Program.Version} hai). Abhi update karun? (khud download, jaanch aur restart)",
                    "HarkDesktop update", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (jawab == DialogResult.Yes)
                {
                    var rel = await SelfUpdater.LatestAsync();
                    if (rel != null) await SelfUpdater.InstallAsync(rel, new Progress<string>(_ => { }));
                }
            }
            else if (manual)
            {
                MessageBox.Show($"Sabse naya version hai ({Program.Version}).",
                    "HarkDesktop update");
            }
        }
        catch (Exception e)
        {
            if (manual)
                MessageBox.Show($"Update check nahi hua: {e.Message}", "HarkDesktop update");
        }
    }
}
