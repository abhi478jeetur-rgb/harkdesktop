using System.Text.Json.Nodes;

namespace HarkDesktop;

// ---------------------------------------------------------------------------
// Kai agent saath (v0.6): har agent ki apni pehchan, apna hissa, apni Pause,
// apni lease. Saajha board jahan har agent dusre ki haalat (goal/doing/next,
// kis window me, kiske paas lease) padh sake aur note chhod sake.
//
// Pehle "plan" aakhiri agent ke naam par likh jata tha (Activity.Agent ek hi
// tha aur plan uske set hone se pehle chalta tha) — teen agent ka plan ek-dusre
// ke upar. Ab har command apne agent ke naam se chalta hai (AsyncLocal).
// ---------------------------------------------------------------------------
public static class Agents
{
    public sealed class State
    {
        public string Name = "", Goal = "", Doing = "", NotDoing = "", Next = "", Using = "", Target = "";
        public long TargetHandle;
        public string LastCmd = "";
        public bool Paused;
        public DateTime Last;
        public int Commands;

        public State Copy() => (State)MemberwiseClone();
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, State> Boards = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<(DateTime At, string Agent, string Text)> Notes = new();
    private static readonly AsyncLocal<string?> CurrentAgent = new();
    public static Func<DateTime> Now = () => DateTime.Now;

    public static event Action? Changed;

    // Abhi chal rahe command ka agent (isi thread/flow ka).
    public static string Current => CurrentAgent.Value ?? "agent";

    public static string Clean(string? raw)
    {
        var a = (raw ?? "").Trim();
        if (a.Length == 0) a = "agent";
        if (a.Length > 40) a = a[..40];
        return a;
    }

    public static IDisposable Enter(string agent)
    {
        var before = CurrentAgent.Value;
        CurrentAgent.Value = Clean(agent);
        Touch(CurrentAgent.Value);
        return new Restore(() => CurrentAgent.Value = before);
    }

    private sealed class Restore : IDisposable
    {
        private Action? _a;
        public Restore(Action a) => _a = a;
        public void Dispose() { _a?.Invoke(); _a = null; }
    }

    private static State BoardOf(string agent)
    {
        if (!Boards.TryGetValue(agent, out var b)) Boards[agent] = b = new State { Name = agent };
        b.Last = Now();
        return b;
    }

    public static void Touch(string agent, string? cmd = null)
    {
        lock (Gate)
        {
            var b = BoardOf(Clean(agent));
            if (cmd != null) { b.LastCmd = cmd; b.Commands++; }
        }
        Changed?.Invoke();
    }

    public static void SetPlan(string agent, string? goal, string? doing, string? notDoing, string? next, string? usingWhat)
    {
        lock (Gate)
        {
            var b = BoardOf(Clean(agent));
            if (goal != null) b.Goal = Clip(goal, 160);
            if (doing != null) b.Doing = Clip(doing, 220);
            if (notDoing != null) b.NotDoing = Clip(notDoing, 220);
            if (next != null) b.Next = Clip(next, 260);
            if (usingWhat != null) b.Using = Clip(usingWhat, 120);
        }
        Changed?.Invoke();
    }

    public static void ClearPlan(string agent)
    {
        lock (Gate)
        {
            var b = BoardOf(Clean(agent));
            b.Goal = b.Doing = b.NotDoing = b.Next = b.Using = "";
        }
        Changed?.Invoke();
    }

    public static void SetTarget(string agent, long handle, string label)
    {
        lock (Gate)
        {
            var b = BoardOf(Clean(agent));
            b.TargetHandle = handle;
            b.Target = Clip(label, 80);
        }
        Changed?.Invoke();
    }

    public static State? Get(string agent)
    {
        lock (Gate) return Boards.TryGetValue(Clean(agent), out var b) ? b.Copy() : null;
    }

    // ---- Malik ki ek-agent Pause (baaki chalte rahein) ----
    public static bool IsPaused(string agent)
    {
        lock (Gate) return Boards.TryGetValue(Clean(agent), out var b) && b.Paused;
    }

    public static void SetPaused(string agent, bool paused)
    {
        lock (Gate) BoardOf(Clean(agent)).Paused = paused;
        Log.Write($"agent \"{agent}\" {(paused ? "ROKA (malik)" : "phir chalu")}");
        Changed?.Invoke();
    }

    public static void TogglePaused(string agent) => SetPaused(agent, !IsPaused(agent));

    public static List<State> Active(int minutes = 15)
    {
        lock (Gate)
            return Boards.Values
                .Where(b => b.Paused || Now() - b.Last < TimeSpan.FromMinutes(minutes))
                .OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
                .Select(b => b.Copy()).ToList();
    }

    public static void AddNote(string agent, string text)
    {
        lock (Gate)
        {
            Notes.AddLast((Now(), Clean(agent), Clip(text, 400)));
            while (Notes.Count > 40) Notes.RemoveFirst();
        }
        Changed?.Invoke();
    }

    public static void Reset()
    {
        lock (Gate) { Boards.Clear(); Notes.Clear(); }
        Changed?.Invoke();
    }

    // Saajha board: har agent dusre ko dekh sake — takraav se pehle padho.
    public static JsonObject BoardJson(string? me = null)
    {
        var agents = new JsonArray();
        var leases = WindowLeases.Snapshot();
        foreach (var b in Active(60))
        {
            var held = leases.Where(l => l.Agent.Equals(b.Name, StringComparison.OrdinalIgnoreCase))
                .Select(l => (JsonNode)$"{l.Label} ({l.SecondsLeft}s)").ToArray();
            agents.Add(new JsonObject
            {
                ["agent"] = b.Name,
                ["me"] = me != null && b.Name.Equals(me, StringComparison.OrdinalIgnoreCase),
                ["goal"] = b.Goal, ["doing"] = b.Doing, ["not_doing"] = b.NotDoing, ["next"] = b.Next,
                ["window"] = b.Target, ["last_cmd"] = b.LastCmd,
                ["paused"] = b.Paused,
                ["leases"] = new JsonArray(held),
                ["seconds_ago"] = (int)(Now() - b.Last).TotalSeconds,
            });
        }
        var notes = new JsonArray();
        lock (Gate)
            foreach (var n in Notes)
                notes.Add($"[{n.At:HH:mm:ss}] {n.Agent}: {n.Text}");
        return new JsonObject
        {
            ["agents"] = agents,
            ["notes"] = notes,
            ["rule"] = "padhna sab kar sakte hain; likhna (tap/type/key) ek window par ek samay ek agent — lease dekho",
        };
    }

    public static string Clip(string s, int max)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}

// ---------------------------------------------------------------------------
// Likhne ki lease: ek window par ek samay ek hi agent likhe (tap/type/key/
// scroll). Har likhne par taaza hoti hai; 20 s chup rahe to apne aap khatam.
// Padhna kabhi nahi rukta.
// ---------------------------------------------------------------------------
public static class WindowLeases
{
    public static TimeSpan Span = TimeSpan.FromSeconds(20);
    public static Func<DateTime> Now = () => DateTime.UtcNow;
    private sealed record Lease(string Agent, string Label, DateTime Until);
    private static readonly object Gate = new();
    private static readonly Dictionary<long, Lease> Map = new();

    public static void Claim(long handle, string agent, string label)
    {
        agent = Agents.Clean(agent);
        lock (Gate)
        {
            if (Map.TryGetValue(handle, out var l) && l.Until > Now()
                && !l.Agent.Equals(agent, StringComparison.OrdinalIgnoreCase))
            {
                var left = Math.Max(1, (int)Math.Ceiling((l.Until - Now()).TotalSeconds));
                throw new CommandError("LEASE_BUSY",
                    $"lease dusre ke paas hai: \"{label}\" par abhi \"{l.Agent}\" likh raha hai ({left}s). " +
                    "Padh sakte ho; likhne ke liye ruko, board dekho, ya dusri window lo",
                    new JsonObject { ["holder"] = l.Agent, ["seconds_left"] = left, ["window"] = label });
            }
            Map[handle] = new Lease(agent, label, Now() + Span);
        }
    }

    public static string? Holder(long handle)
    {
        lock (Gate)
            return Map.TryGetValue(handle, out var l) && l.Until > Now() ? l.Agent : null;
    }

    public static void ReleaseAll(string agent)
    {
        lock (Gate)
            foreach (var k in Map.Where(kv => kv.Value.Agent.Equals(agent, StringComparison.OrdinalIgnoreCase))
                         .Select(kv => kv.Key).ToList())
                Map.Remove(k);
    }

    public static void Reset() { lock (Gate) Map.Clear(); }

    public static List<(long Handle, string Agent, string Label, int SecondsLeft)> Snapshot()
    {
        lock (Gate)
            return Map.Where(kv => kv.Value.Until > Now())
                .Select(kv => (kv.Key, kv.Value.Agent, kv.Value.Label,
                    (int)Math.Ceiling((kv.Value.Until - Now()).TotalSeconds)))
                .ToList();
    }
}

// ---------------------------------------------------------------------------
// Har agent ke apne ref: agent A ka "screen" agent B ke @e12 ko badal na de.
// (Pehle ek hi saajha ref-suchi thi — B ka @e12 A ki screen ka element ban
// sakta tha: galat click.)
// ---------------------------------------------------------------------------
public sealed class PerAgent<T> where T : class
{
    private readonly object _gate = new();
    private readonly Dictionary<string, T> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<T> _make;
    public PerAgent(Func<T> make) => _make = make;

    public T For(string agent)
    {
        lock (_gate)
        {
            if (!_map.TryGetValue(agent, out var v)) _map[agent] = v = _make();
            return v;
        }
    }

    public T Current => For(Agents.Current);
}
