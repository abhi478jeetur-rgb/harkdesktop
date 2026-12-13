using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace HarkDesktop;

// ---------------------------------------------------------------------------
// Outcome pakka + duplicate-rok.
// Helper har likhne wale command ke saath ek "_rid" bhejta hai. Wahi rid
// dobara aaye (judav toota, helper ne poochha) to command dobara NAHI chalta —
// pichla nateeja wapas jata hai. "outcome" command batata hai: sent (ho gaya),
// running (chal raha), not_sent (yahan pahuncha hi nahi).
// ---------------------------------------------------------------------------
public static class Outcomes
{
    private sealed class Entry
    {
        public string State = "running";
        public JsonNode? Result;
        public string? Error;
        public DateTime At = DateTime.UtcNow;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Map = new();
    private static readonly Queue<string> Order = new();
    private const int Max = 200;

    public static bool ValidRid(string? rid) =>
        rid != null && rid.Length is >= 8 and <= 64 && rid.All(c => char.IsLetterOrDigit(c) || c == '-');

    // true = naya, chalao. false = pehle aa chuka (existing me haalat).
    public static bool TryBegin(string rid, out JsonObject existing)
    {
        lock (Gate)
        {
            if (Map.TryGetValue(rid, out var e))
            {
                existing = Describe(rid, e);
                existing["duplicate"] = true;
                return false;
            }
            Map[rid] = new Entry();
            Order.Enqueue(rid);
            while (Order.Count > Max) Map.Remove(Order.Dequeue());
            existing = new JsonObject();
            return true;
        }
    }

    public static void Finish(string rid, JsonNode? result, string? error)
    {
        lock (Gate)
        {
            if (!Map.TryGetValue(rid, out var e)) return;
            e.State = error == null ? "sent" : "failed";
            e.Result = result?.DeepClone();
            e.Error = error;
            e.At = DateTime.UtcNow;
        }
    }

    public static JsonObject Query(string rid)
    {
        lock (Gate)
        {
            return Map.TryGetValue(rid, out var e)
                ? Describe(rid, e)
                : new JsonObject
                {
                    ["rid"] = rid,
                    ["outcome"] = "not_sent",
                    ["note"] = "ye command PC tak pahuncha hi nahi (ya app restart hua) — dobara bhejna surakshit hai",
                };
        }
    }

    private static JsonObject Describe(string rid, Entry e) => new()
    {
        ["rid"] = rid,
        ["outcome"] = e.State,       // running / sent / failed
        ["result"] = e.Result?.DeepClone(),
        ["error"] = e.Error,
        ["at"] = e.At.ToString("o"),
    };
}

// ---------------------------------------------------------------------------
// Screenshot tukdon me: ek bada jawab beech me toot-ta tha. Ab tasveer PC par
// rehti hai, jawab me sirf pehla tukda (24 KB) + ginati + sha256. Baaki
// tukde "screenshot_chunk" se — padhne wala command, retry surakshit.
// ---------------------------------------------------------------------------
public static class BigStore
{
    public static int InlineLimit = 900; // selftest chhota karke parakhta hai
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (byte[] Data, DateTime At)> Items = new();

    public static JsonObject Wrap(string json)
    {
        var raw = System.Text.Encoding.UTF8.GetBytes(json);
        using var ms = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, true))
            gz.Write(raw, 0, raw.Length);
        var data = ms.ToArray();
        var id = Guid.NewGuid().ToString("N")[..12];
        lock (Gate)
        {
            foreach (var old in Items.Where(s => DateTime.UtcNow - s.Value.At > TimeSpan.FromMinutes(5)).Select(s => s.Key).ToList())
                Items.Remove(old);
            while (Items.Count >= 16) Items.Remove(Items.OrderBy(s => s.Value.At).First().Key);
            Items[id] = (data, DateTime.UtcNow);
        }
        return new JsonObject
        {
            ["_big"] = id,
            ["bytes"] = data.Length,
            ["raw_bytes"] = raw.Length,
            ["sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant(),
        };
    }

    public static JsonObject Piece(string id, int offset, int len)
    {
        byte[] data;
        lock (Gate)
        {
            if (!Items.TryGetValue(id, out var s))
                throw new CommandError("big_expired", "ye jawab ab PC par nahi (5 min) — command dobara padho");
            data = s.Data;
        }
        len = Math.Clamp(len, 256, 16 * 1024);
        if (offset < 0 || offset > data.Length) throw new CommandError("bad_args", "offset galat");
        var n = Math.Min(len, data.Length - offset);
        return new JsonObject { ["offset"] = offset, ["b64"] = Convert.ToBase64String(data, offset, n) };
    }
}

public static class ShotStore
{
    public const int ChunkBytes = 24 * 1024;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (byte[] Data, DateTime At)> Shots = new();

    public static string Put(byte[] data)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        lock (Gate)
        {
            // Purani tasveerein 5 minute baad, aur 4 se zyada nahi.
            foreach (var old in Shots.Where(s => DateTime.UtcNow - s.Value.At > TimeSpan.FromMinutes(5))
                         .Select(s => s.Key).ToList())
                Shots.Remove(old);
            while (Shots.Count >= 4)
                Shots.Remove(Shots.OrderBy(s => s.Value.At).First().Key);
            Shots[id] = (data, DateTime.UtcNow);
        }
        return id;
    }

    public static int Chunks(int length) => Math.Max(1, (length + ChunkBytes - 1) / ChunkBytes);

    public static JsonObject Chunk(string id, int index)
    {
        byte[] data;
        lock (Gate)
        {
            if (!Shots.TryGetValue(id, out var s))
                throw new CommandError("shot_expired", "ye tasveer ab PC par nahi hai — naya screenshot lo");
            data = s.Data;
        }
        var total = Chunks(data.Length);
        if (index < 0 || index >= total)
            throw new CommandError("bad_args", $"tukda {index} nahi hai (kul {total})");
        var start = index * ChunkBytes;
        var len = Math.Min(ChunkBytes, data.Length - start);
        return new JsonObject
        {
            ["shot_id"] = id,
            ["index"] = index,
            ["chunks"] = total,
            ["base64"] = Convert.ToBase64String(data, start, len),
        };
    }
}

// ---------------------------------------------------------------------------
// Ijazat malik se, panel par hi. Agent ka "allow_foreground" ab apne aap
// ijazat nahi hai — panel par sawaal aata hai, malik Haan/Na dabata hai.
// "10 minute tak haan" = screen lease. Lease me baar-baar nahi poochhta.
// ---------------------------------------------------------------------------
public static class Permission
{
    public sealed class Ask
    {
        public string Question = "";
        public string Agent = "";
        public readonly TaskCompletionSource<int> Answer = new(); // 0 na, 1 haan, 2 lease
        public DateTime At = DateTime.Now;
    }

    private static readonly object Gate = new();
    public static Ask? Pending { get; private set; }
    public static DateTime LeaseUntil { get; private set; } = DateTime.MinValue;
    public static event Action? Changed;
    public static Func<bool>? IsReadOnly; // Config se

    public static bool LeaseActive => DateTime.Now < LeaseUntil;
    public static TimeSpan LeaseLeft => LeaseActive ? LeaseUntil - DateTime.Now : TimeSpan.Zero;

    public static void Revoke()
    {
        LeaseUntil = DateTime.MinValue;
        lock (Gate) Pending?.Answer.TrySetResult(0);
        Changed?.Invoke();
    }

    public static void GrantLease(TimeSpan span)
    {
        LeaseUntil = DateTime.Now + span;
        Changed?.Invoke();
    }

    // Relay thread se: malik ke jawab tak (zyada se zyada timeout) rukta hai.
    public static bool Request(string question, string agent, int timeoutMs = 45000)
    {
        if (LeaseActive) return true;
        Ask ask;
        lock (Gate)
        {
            if (Pending != null)
                throw new CommandError("PERMISSION_BUSY", "pehle wala sawaal abhi malik ke saamne hai");
            ask = new Ask { Question = question, Agent = agent };
            Pending = ask;
        }
        Changed?.Invoke();
        Log.Write($"ijazat maangi: {question}");
        try
        {
            if (!ask.Answer.Task.Wait(timeoutMs))
                throw new CommandError("PERMISSION_TIMEOUT",
                    "malik ne panel par jawab nahi diya (45s) — kaam roka, kuch nahi chhua");
            var answer = ask.Answer.Task.Result;
            if (answer == 2) GrantLease(TimeSpan.FromMinutes(10));
            Log.Write($"ijazat jawab: {(answer == 0 ? "NA" : answer == 2 ? "HAAN (10 min)" : "HAAN")}");
            return answer != 0;
        }
        finally
        {
            lock (Gate) { if (Pending == ask) Pending = null; }
            Changed?.Invoke();
        }
    }

    public static void Answer(int value)
    {
        Ask? ask;
        lock (Gate) ask = Pending;
        ask?.Answer.TrySetResult(value);
    }
}

// ---------------------------------------------------------------------------
// Raasta-jaanch: file aana-jaana sirf ijazat wale folder me. "..", junction
// chaal, system folder sab rok. Default: Downloads\HarkDesktop.
// ---------------------------------------------------------------------------
public static class PathGuard
{
    public static string DefaultInbox =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "HarkDesktop");

    public static IEnumerable<string> Roots(Config cfg)
    {
        yield return DefaultInbox;
        foreach (var f in cfg.AllowedFolders)
            if (!string.IsNullOrWhiteSpace(f)) yield return f;
    }

    public static string Resolve(Config cfg, string? requested, bool forWrite)
    {
        var raw = string.IsNullOrWhiteSpace(requested) ? DefaultInbox : requested.Trim();
        if (raw.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            throw new CommandError("BAD_PATH", "raaste me galat akshar hain");
        // Sirf naam diya to inbox me.
        if (!Path.IsPathRooted(raw)) raw = Path.Combine(DefaultInbox, raw);
        var full = Path.GetFullPath(raw);
        var ok = Roots(cfg).Any(r => IsUnder(full, Path.GetFullPath(r)));
        if (!ok)
            throw new CommandError("PATH_NOT_ALLOWED",
                $"\"{full}\" ijazat wale folder me nahi hai — Downloads\\HarkDesktop ya tray me jode folder hi chalenge");
        // Junction/symlink se bahar bhaagna rok: har upar wala hissa asli ho.
        var probe = forWrite ? Path.GetDirectoryName(full)! : full;
        for (var d = new DirectoryInfo(probe); d != null; d = d.Parent)
            if (d.Exists && d.LinkTarget != null)
                throw new CommandError("PATH_NOT_ALLOWED", $"\"{d.FullName}\" link/junction hai — rok diya");
        return full;
    }

    public static bool IsUnder(string path, string root)
    {
        root = root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        return (path.TrimEnd('\\', '/') + Path.DirectorySeparatorChar)
            .StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }
}

// ---------------------------------------------------------------------------
// File aana-jaana, resume ke saath. Relay ke R2 tukde (8 MB). Helper admin
// token se seemit URL banata hai aur PC ko deta hai; PC ko admin token kabhi
// nahi milta. Jo tukde pahunch chuke, dobara nahi chadhte/utarte.
// ---------------------------------------------------------------------------
public static class FileTransfer
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    // Relay ki file URL hi chalegi — PC kisi aur jagah data na bheje.
    private static void CheckUrl(Config cfg, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https"
            || !Uri.TryCreate(cfg.Relay, UriKind.Absolute, out var relay)
            || !u.Host.Equals(relay.Host, StringComparison.OrdinalIgnoreCase)
            || !u.AbsolutePath.StartsWith("/files/"))
            throw new CommandError("BAD_URL", "file URL apne relay ki nahi hai — rok diya");
    }

    // PC se bahar: path -> relay
    public static JsonObject Upload(Config cfg, JsonObject args, Action<string> progress)
    {
        var path = PathGuard.Resolve(cfg, args["path"]?.GetValue<string>(), forWrite: false);
        if (!File.Exists(path)) throw new CommandError("not_found", $"file nahi mili: {path}");
        var template = args["url_template"]?.GetValue<string>() ?? throw new CommandError("bad_args", "url_template chahiye");
        var statusUrl = args["status_url"]?.GetValue<string>() ?? throw new CommandError("bad_args", "status_url chahiye");
        var completeUrl = args["complete_url"]?.GetValue<string>() ?? throw new CommandError("bad_args", "complete_url chahiye");
        var key = args["key"]?.GetValue<string>() ?? "";
        var chunkSize = args["chunk_size"]?.GetValue<int>() ?? 8 * 1024 * 1024;
        foreach (var u in new[] { template, statusUrl, completeUrl }) CheckUrl(cfg, u);

        var size = new FileInfo(path).Length;
        var chunks = (int)Math.Max(1, (size + chunkSize - 1) / chunkSize);
        var have = PresentParts(statusUrl);
        var shas = new JsonArray();
        var sent = 0;
        using var fs = File.OpenRead(path);
        var buf = new byte[chunkSize];
        for (var i = 0; i < chunks; i++)
        {
            fs.Position = (long)i * chunkSize;
            var len = ReadFull(fs, buf, (int)Math.Min(chunkSize, size - fs.Position));
            shas.Add(Convert.ToHexString(SHA256.HashData(buf.AsSpan(0, len))).ToLowerInvariant());
            if (have.TryGetValue(i, out var got) && got == len) continue; // resume
            using var content = new ByteArrayContent(buf, 0, len);
            Retry(() =>
            {
                using var resp = Http.PutAsync(template.Replace("{index}", i.ToString()), content).Result;
                if (!resp.IsSuccessStatusCode) throw new IOException($"tukda {i}: HTTP {(int)resp.StatusCode}");
            });
            sent++;
            progress($"file bhej raha: {i + 1}/{chunks}");
        }
        var token = new Uri(completeUrl).Query.Split("t=").LastOrDefault() ?? "";
        var body = new JsonObject
        {
            ["key"] = key,
            ["token"] = Uri.UnescapeDataString(token),
            ["size"] = size,
            ["chunks"] = chunks,
            ["chunk_size"] = chunkSize,
            ["filename"] = Path.GetFileName(path),
            ["chunk_sha256"] = shas,
        };
        using var done = Http.PostAsync(completeUrl,
            new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")).Result;
        if (!done.IsSuccessStatusCode)
            throw new CommandError("upload_incomplete",
                $"tukde chadh gaye par relay ne file poori nahi maani (HTTP {(int)done.StatusCode}) — dobara chalao, sirf bache tukde jayenge");
        return new JsonObject
        {
            ["outcome"] = "sent", ["key"] = key, ["size"] = size, ["chunks"] = chunks,
            ["chunks_sent_now"] = sent, ["resumed"] = sent < chunks, ["file"] = path,
        };
    }

    // PC me andar: relay -> path (adhoori file .part me, resume wahi se)
    public static JsonObject Download(Config cfg, JsonObject args, Action<string> progress)
    {
        var template = args["url_template"]?.GetValue<string>() ?? throw new CommandError("bad_args", "url_template chahiye");
        var manifestUrl = args["manifest_url"]?.GetValue<string>() ?? throw new CommandError("bad_args", "manifest_url chahiye");
        CheckUrl(cfg, template); CheckUrl(cfg, manifestUrl);
        var manifest = JsonNode.Parse(Http.GetStringAsync(manifestUrl).Result) as JsonObject
            ?? throw new CommandError("manifest_bad", "manifest padha nahi gaya");
        var m = manifest["manifest"] as JsonObject ?? manifest;
        var size = m["size"]!.GetValue<long>();
        var chunks = m["chunks"]!.GetValue<int>();
        var chunkSize = m["chunk_size"]?.GetValue<int>() ?? 8 * 1024 * 1024;
        var name = Path.GetFileName(args["name"]?.GetValue<string>() ?? m["filename"]?.GetValue<string>() ?? "file");
        var dest = PathGuard.Resolve(cfg, args["path"]?.GetValue<string>() is { } p
            ? (Directory.Exists(p) || p.EndsWith('\\') ? Path.Combine(p, name) : p)
            : Path.Combine(PathGuard.DefaultInbox, name), forWrite: true);
        if (File.Exists(dest) && args["overwrite"]?.GetValue<bool>() != true)
            throw new CommandError("exists", $"\"{dest}\" pehle se hai — overwrite=true bhejo ya naya naam do");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var part = dest + ".part";
        var shaList = (m["chunk_sha256"] as JsonArray)?.Select(n => n?.GetValue<string>()).ToList();
        using (var fs = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite))
        {
            var buf = new byte[chunkSize];
            var fetched = 0;
            for (var i = 0; i < chunks; i++)
            {
                var start = (long)i * chunkSize;
                var len = (int)Math.Min(chunkSize, size - start);
                // Resume: tukda pehle se sahi hai to chhodo.
                if (fs.Length >= start + len && shaList?[i] is string want)
                {
                    fs.Position = start;
                    ReadFull(fs, buf, len);
                    if (Convert.ToHexString(SHA256.HashData(buf.AsSpan(0, len))).Equals(want, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                byte[] data = Array.Empty<byte>();
                Retry(() => data = Http.GetByteArrayAsync(template.Replace("{index}", i.ToString())).Result);
                if (data.Length != len) throw new CommandError("chunk_bad", $"tukda {i} ka aakar galat aaya");
                if (shaList?[i] is string w2 && !Convert.ToHexString(SHA256.HashData(data)).Equals(w2, StringComparison.OrdinalIgnoreCase))
                    throw new CommandError("chunk_bad", $"tukda {i} ka sha256 nahi mila — dobara chalao");
                fs.Position = start;
                fs.Write(data);
                fetched++;
                progress($"file utaar raha: {i + 1}/{chunks}");
            }
            fs.SetLength(size);
        }
        File.Move(part, dest, overwrite: true);
        return new JsonObject { ["outcome"] = "sent", ["file"] = dest, ["size"] = size, ["chunks"] = chunks };
    }

    private static Dictionary<int, long> PresentParts(string statusUrl)
    {
        var map = new Dictionary<int, long>();
        try
        {
            var s = JsonNode.Parse(Http.GetStringAsync(statusUrl).Result);
            foreach (var p in (s?["parts"] as JsonArray) ?? new JsonArray())
                map[p!["index"]!.GetValue<int>()] = p["size"]!.GetValue<long>();
        }
        catch { /* status na mile to sab bhejo */ }
        return map;
    }

    private static int ReadFull(Stream s, byte[] buf, int len)
    {
        var read = 0;
        while (read < len)
        {
            var n = s.Read(buf, read, len - read);
            if (n == 0) break;
            read += n;
        }
        return read;
    }

    private static void Retry(Action action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { action(); return; }
            catch (Exception) when (attempt < 4) { Thread.Sleep(500 * attempt); }
        }
    }
}

// ---------------------------------------------------------------------------
// Panel se ek-click update: GitHub release se zip, sha256 jaanch (release ke
// saath .sha256 file), chalti exe ka naam badal kar (.old) nayi rakho, naya
// chalao, purana band. Agle start par .old mit jata hai. Zip dobara nahi.
// ---------------------------------------------------------------------------
public static class SelfUpdater
{
    public const string Repo = "abhi478jeetur-rgb/harkdesktop";

    public sealed record Release(string Tag, Version Version, string ZipUrl, string? ShaUrl);

    public static void CleanupOld()
    {
        try
        {
            var old = Environment.ProcessPath + ".old";
            if (File.Exists(old)) File.Delete(old);
        }
        catch { }
    }

    public static async Task<Release?> LatestAsync()
    {
        using var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("HarkDesktop/" + Program.Version);
        var json = JsonNode.Parse(await http.GetStringAsync(
            $"https://api.github.com/repos/{Repo}/releases/latest")) as JsonObject;
        var tag = json?["tag_name"]?.GetValue<string>() ?? "";
        if (!Version.TryParse(tag.TrimStart('v'), out var v)) return null;
        string? zip = null, sha = null;
        foreach (var a in (json?["assets"] as JsonArray) ?? new JsonArray())
        {
            var name = a?["name"]?.GetValue<string>() ?? "";
            var url = a?["browser_download_url"]?.GetValue<string>();
            if (name.EndsWith("-win-x64.zip")) zip = url;
            else if (name.EndsWith("-win-x64.zip.sha256")) sha = url;
        }
        return zip == null ? null : new Release(tag, v, zip, sha);
    }

    public static bool IsNewer(Version latest, string current) =>
        Version.TryParse(current, out var c) && latest > c;

    public static async Task InstallAsync(Release rel, IProgress<string> progress)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("exe ka raasta nahi mila");
        var dir = Path.GetDirectoryName(exe)!;
        var tmp = Path.Combine(Path.GetTempPath(), "HarkDesktop-update-" + rel.Tag);
        Directory.CreateDirectory(tmp);
        var zipPath = Path.Combine(tmp, "update.zip");
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("HarkDesktop/" + Program.Version);
        progress.Report("download ho raha hai…");
        await using (var src = await http.GetStreamAsync(rel.ZipUrl))
        await using (var dst = File.Create(zipPath))
            await src.CopyToAsync(dst);
        if (rel.ShaUrl != null)
        {
            progress.Report("jaanch (sha256)…");
            var want = (await http.GetStringAsync(rel.ShaUrl)).Trim().Split(' ')[0];
            await using var f = File.OpenRead(zipPath);
            var got = Convert.ToHexString(await SHA256.HashDataAsync(f));
            if (!got.Equals(want, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("download ki sha256 nahi mili — update roka, purana version chalta rahega");
        }
        var extract = Path.Combine(tmp, "x");
        if (Directory.Exists(extract)) Directory.Delete(extract, true);
        ZipFile.ExtractToDirectory(zipPath, extract);
        var newExe = Path.Combine(extract, "HarkDesktop.exe");
        if (!File.Exists(newExe)) throw new InvalidOperationException("zip me HarkDesktop.exe nahi mili");
        progress.Report("badal raha hai…");
        var old = exe + ".old";
        if (File.Exists(old)) File.Delete(old);
        File.Move(exe, old);                 // chalti exe ka naam badal sakte hain
        try { File.Copy(newExe, exe); }
        catch { File.Move(old, exe); throw; } // galti par purana wapas
        foreach (var extra in Directory.GetFiles(extract).Where(f => !f.EndsWith("HarkDesktop.exe")))
            try { File.Copy(extra, Path.Combine(dir, Path.GetFileName(extra)), true); } catch { }
        progress.Report("naya version chalu ho raha hai…");
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Arguments = "--after-update" });
        Application.Exit();
    }
}
