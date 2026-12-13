using System.Text.Json.Nodes;

namespace HarkDesktop;

// Popup / bigad ki khabar: har status/board/windows jaanch par abhi ki
// khidkiyaan pichhli jaanch se milao. Nayi khidki (popup, error, UAC jaisi)
// ya saamne wali khidki badli ho to jawab me "alerts" aata hai — agent
// andha aage na badhe, pehle dekhe kya aaya. Pehli jaanch par koi alert
// nahi (aadhar banta hai). Apni panel/Pause khidkiyaan ginni nahi jaati.
public static class WindowWatch
{
    private static readonly object Gate = new();
    private static Dictionary<long, string>? _known; // handle -> "process|title"
    private static long _fg;

    public static JsonArray Check()
    {
        var now = new Dictionary<long, string>();
        foreach (var w in Native.VisibleWindows())
        {
            if (CommandHandler.IsOwnWindow(w.Handle)) continue;
            now[(long)w.Handle] = w.Process + "|" + w.Title;
        }
        var fg = (long)Native.GetForegroundWindow();
        var alerts = new JsonArray();
        lock (Gate)
        {
            if (_known != null)
            {
                foreach (var (h, label) in now)
                    if (!_known.ContainsKey(h))
                        alerts.Add(new JsonObject
                        {
                            ["kind"] = "nayi_khidki",
                            ["window"] = label.Split('|', 2)[1],
                            ["process"] = label.Split('|', 2)[0],
                            ["handle"] = h,
                            ["note"] = "nayi khidki/popup aaya hai — aage badhne se pehle screen dekho",
                        });
                foreach (var (h, label) in _known)
                    if (!now.ContainsKey(h))
                        alerts.Add(new JsonObject
                        {
                            ["kind"] = "khidki_band",
                            ["window"] = label.Split('|', 2)[1],
                            ["process"] = label.Split('|', 2)[0],
                            ["handle"] = h,
                        });
                if (fg != 0 && _fg != 0 && fg != _fg && now.TryGetValue(fg, out var fgLabel))
                    alerts.Add(new JsonObject
                    {
                        ["kind"] = "saamne_badli",
                        ["window"] = fgLabel.Split('|', 2)[1],
                        ["process"] = fgLabel.Split('|', 2)[0],
                        ["handle"] = fg,
                    });
            }
            _known = now;
            _fg = fg;
        }
        return alerts;
    }
}
