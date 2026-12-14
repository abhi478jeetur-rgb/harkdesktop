using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace HarkDesktop;

// ---------------------------------------------------------------------------
// Core: Windows se aazaad hissa (Linux par unit test hota hai).
// ---------------------------------------------------------------------------

public sealed class CommandError : Exception
{
    public string Code { get; }
    // Error ke saath agent ke kaam ki cheez (taaza naksha, candidates...).
    public JsonObject? Data2 { get; }
    public CommandError(string code, string message, JsonObject? data = null) : base(message)
    {
        Code = code;
        Data2 = data;
    }
}

public static class Log
{
    private static readonly object Gate = new();
    // App isse Config.LogPath par set karta hai; test me null = chup.
    public static string? FilePath;

    public static void Write(string message)
    {
        var path = FilePath;
        if (path == null) return;
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch { /* log fail ho to app na ruke */ }
    }
}

// ---------------------------------------------------------------------------
// Bada jawab, gine hue tukdon me (v0.6).
//
// Jad: relay ke raaste bada HTTP jawab beech me girta hai (asli PC par naap:
// 1,369 byte ke gunaank par toot, 13-33 KB par bhi). Isliye PC bada jawab
// gzip karke apne paas rakhta hai aur sirf chhota lifafa bhejta hai:
//   {_big, v:2, bytes, raw_bytes, sha256, chunk, chunks}
// Helper har tukda alag maangta hai — "piece" {id, seq} — aur har tukde ke
// saath uska apna sha256 + offset + len aata hai. Jo tukda gire/bigde, sirf
// wahi dobara maanga jata hai (zarurat ho to aur chhote hisson me:
// {id, offset, len}). Aakhir me poore ka sha256. Tasveer chhoti nahi hoti.
// ---------------------------------------------------------------------------
public static class BigStore
{
    public static int InlineLimit = 900;      // isse bada jawab lifafe me (helper `_pieces`=true)
    public static int RelayInlineLimit = 256 * 1024; // relay khud rakhta ho ("relay") tab bhi WS seema se neeche
    public const int DefaultChunk = 8192;     // ek tukda ~11 KB JSON; gire to helper chhote hisso me baantta hai
    public const int MinPiece = 256;
    public const int MaxPiece = 16 * 1024;
    private const int MaxItems = 64;          // 5+ agent x kai bade jawab
    private const long MaxTotalBytes = 64L * 1024 * 1024;
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private sealed record Item(byte[] Data, int Chunk, DateTime At);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Item> Items = new();

    public static int Count { get { lock (Gate) return Items.Count; } }

    // Helper ne kya maanga: true = PC rakhe (900 B se upar), "relay" = relay
    // rakhega (PC sirf bahut bada ho tab), na bheje = purana bartav.
    public static JsonNode MaybeWrap(JsonNode result, JsonNode? piecesFlag)
    {
        var mode = PiecesMode(piecesFlag);
        if (mode == null) return result;
        if (mode == "direct") return result; // v0.6.6: direct route is not cut, send whole
        var json = result.ToJsonString();
        var limit = mode == "relay" ? RelayInlineLimit : InlineLimit;
        return Encoding.UTF8.GetByteCount(json) <= limit ? result : Wrap(json);
    }

    public static string? PiecesMode(JsonNode? flag)
    {
        if (flag is not JsonValue v) return null;
        if (v.TryGetValue<bool>(out var b)) return b ? "pc" : null;
        if (v.TryGetValue<string>(out var s)) return s == "relay" ? "relay" : s == "direct" ? "direct" : s is "true" or "pc" ? "pc" : null;
        return null;
    }

    public static JsonObject Wrap(string json, int chunk = DefaultChunk)
    {
        var raw = Encoding.UTF8.GetBytes(json);
        byte[] data;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, true))
                gz.Write(raw, 0, raw.Length);
            data = ms.ToArray();
        }
        chunk = Math.Clamp(chunk, MinPiece, MaxPiece);
        var id = Guid.NewGuid().ToString("N")[..16];
        lock (Gate)
        {
            Prune();
            while (Items.Count >= MaxItems || (Items.Count > 0 && TotalBytes() + data.Length > MaxTotalBytes))
                Items.Remove(Items.OrderBy(s => s.Value.At).First().Key);
            Items[id] = new Item(data, chunk, DateTime.UtcNow);
        }
        return new JsonObject
        {
            ["_big"] = id,
            ["v"] = 2,
            ["bytes"] = data.Length,
            ["raw_bytes"] = raw.Length,
            ["sha256"] = Hex(SHA256.HashData(data)),
            ["chunk"] = chunk,
            ["chunks"] = Math.Max(1, (data.Length + chunk - 1) / chunk),
            ["enc"] = "gzip",
        };
    }

    // seq diya: wahi gina hua tukda. offset+len diya: koi bhi chhota hissa
    // (gire tukde ko chhote hisson me lena). Har jawab me us hisse ka sha256.
    public static JsonObject Piece(JsonObject args)
    {
        var id = args["id"]?.GetValue<string>() ?? "";
        Item item;
        lock (Gate)
        {
            if (!Items.TryGetValue(id, out item!))
                throw new CommandError("big_expired",
                    "ye jawab ab PC par nahi raha (10 min ya app restart) — padhne wala command dobara chalao");
        }
        int offset, len;
        int? seq = null;
        if (args["seq"] is JsonValue sv && sv.TryGetValue<int>(out var s))
        {
            var chunks = Math.Max(1, (item.Data.Length + item.Chunk - 1) / item.Chunk);
            if (s < 0 || s >= chunks)
                throw new CommandError("bad_args", $"tukda {s} nahi hai (kul {chunks})");
            seq = s;
            offset = s * item.Chunk;
            len = item.Chunk;
            // Gire tukde ka chhota hissa: seq ke andar sub-offset.
            if (args["sub"] is JsonValue subv && subv.TryGetValue<int>(out var sub))
            {
                if (sub < 0 || sub >= item.Chunk) throw new CommandError("bad_args", "sub galat");
                offset += sub;
                len = item.Chunk - sub;
            }
            if (args["len"] is JsonValue lv && lv.TryGetValue<int>(out var l)) len = Math.Min(len, l);
        }
        else
        {
            offset = args["offset"]?.GetValue<int>() ?? 0;
            len = args["len"]?.GetValue<int>() ?? 4096;
        }
        len = Math.Clamp(len, 1, MaxPiece);
        if (offset < 0 || offset > item.Data.Length) throw new CommandError("bad_args", "offset galat");
        var n = Math.Max(0, Math.Min(len, item.Data.Length - offset));
        if (seq != null) n = Math.Min(n, (seq.Value + 1) * item.Chunk - offset);
        var res = new JsonObject
        {
            ["id"] = id,
            ["offset"] = offset,
            ["len"] = n,
            ["sha256"] = Hex(SHA256.HashData(item.Data.AsSpan(offset, n))),
        };
        if (seq != null) res["seq"] = seq.Value;
        res["b64"] = Convert.ToBase64String(item.Data, offset, n); // aakhir me
        return res;
    }

    public static void Forget(string id) { lock (Gate) Items.Remove(id); }

    private static long TotalBytes() => Items.Values.Sum(i => (long)i.Data.Length);

    private static void Prune()
    {
        foreach (var old in Items.Where(s => DateTime.UtcNow - s.Value.At > Ttl).Select(s => s.Key).ToList())
            Items.Remove(old);
    }

    public static string Hex(byte[] h) => Convert.ToHexString(h).ToLowerInvariant();
}

// ---------------------------------------------------------------------------
// Screenshot ke tukde (purane helper ke liye; naya helper BigStore se leta hai).
// ---------------------------------------------------------------------------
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
            foreach (var old in Shots.Where(s => DateTime.UtcNow - s.Value.At > TimeSpan.FromMinutes(5))
                         .Select(s => s.Key).ToList())
                Shots.Remove(old);
            while (Shots.Count >= 8)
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
// Outcome pakka + duplicate-rok.
// Helper har likhne wale command ke saath ek "_rid" bhejta hai. Wahi rid
// dobara aaye to command dobara NAHI chalta — pichla nateeja wapas jata hai.
// "outcome" command batata hai: sent / running / failed / not_sent.
// ---------------------------------------------------------------------------
public static class Outcomes
{
    private sealed class Entry
    {
        public string State = "running";
        public string Cmd = "";
        public JsonNode? Result;
        public string? Error;
        public DateTime At = DateTime.UtcNow;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Map = new();
    private static readonly Queue<string> Order = new();
    private const int Max = 500;

    public static bool ValidRid(string? rid) =>
        rid != null && rid.Length is >= 8 and <= 64 && rid.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_');

    // true = naya, chalao. false = pehle aa chuka (existing me haalat).
    public static bool TryBegin(string rid, out JsonObject existing, string cmd = "")
    {
        lock (Gate)
        {
            if (Map.TryGetValue(rid, out var e))
            {
                existing = Describe(rid, e);
                existing["duplicate"] = true;
                existing["note"] = "ye command (isi rid se) pehle hi aa chuka tha — dobara nahi chalaya";
                return false;
            }
            Map[rid] = new Entry { Cmd = cmd };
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
        ["cmd"] = e.Cmd,
        ["outcome"] = e.State,       // running / sent / failed
        ["result"] = e.Result?.DeepClone(),
        ["error"] = e.Error,
        ["at"] = e.At.ToString("o"),
    };
}

// ---------------------------------------------------------------------------
// Har command ka saajha raasta (asli app aur test dono isi se): tukde, agent
// ki pehchan, duplicate-rok (_rid), outcome. PC ka asli kaam `run` karta hai.
// ---------------------------------------------------------------------------
public static class Pipeline
{
    public static JsonNode Execute(string cmd, JsonObject args, ISet<string> writeCmds,
        Func<string, JsonObject, string, JsonNode> run)
    {
        var piecesFlag = args["_pieces"]?.DeepClone();
        args.Remove("_pieces");
        if (cmd == "piece") return BigStore.Piece(args);
        if (BigStore.PiecesMode(piecesFlag) != null) args["_big_ok"] = true;
        var agent = Agents.Clean(args["_agent"]?.GetValue<string>());
        using var _ = Agents.Enter(agent);
        if (cmd == "outcome")
            return BigStore.MaybeWrap(
                Outcomes.Query(args["rid"]?.GetValue<string>() ?? throw new CommandError("bad_args", "rid chahiye")),
                piecesFlag);
        // Duplicate-rok: wahi _rid dobara aaye to dobara mat chalao.
        var rid = args["_rid"]?.GetValue<string>();
        if (rid != null && !Outcomes.ValidRid(rid)) rid = null;
        var write = writeCmds.Contains(cmd);
        if (rid != null && write && !Outcomes.TryBegin(rid, out var seen, cmd))
            return BigStore.MaybeWrap(seen, piecesFlag);
        JsonNode res;
        try
        {
            res = run(cmd, args, agent);
            if (rid != null && write)
            {
                Outcomes.Finish(rid, res, null);
                if (res is JsonObject o && o["outcome"] == null) o["outcome"] = "sent";
            }
        }
        catch (CommandError e)
        {
            if (rid != null && write) Outcomes.Finish(rid, null, $"[{e.Code}] {e.Message}");
            throw;
        }
        catch (Exception e)
        {
            if (rid != null && write) Outcomes.Finish(rid, null, e.Message);
            throw;
        }
        return BigStore.MaybeWrap(res, piecesFlag);
    }
}
