// Nakli PC: ASLI RelayClient + Pipeline + BigStore + Outcomes + Agents/lease
// (app/Core se), sirf Windows wala kaam nakli. Relay drop-simulation test isse
// asli helper ke saath chalata hai.
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using HarkDesktop;

var relay = args.Length > 0 ? args[0] : "http://127.0.0.1:8787";
var id = new FakeIdentity { Relay = relay };
var exec = new FakeExecutor();
var client = new RelayClient(id, exec, s => Console.WriteLine("state " + s));
client.Start();
Console.WriteLine("fakepc chalu " + relay);
var stop = new ManualResetEventSlim();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Set();
while (!stop.Wait(1000))
    if (File.Exists(Path.Combine(Path.GetTempPath(), "fakepc.stop"))) break;
Console.WriteLine($"max_parallel {client.MaxSeenInFlight}");

sealed class FakeIdentity : IRelayIdentity
{
    public string Relay { get; set; } = "";
    public string DeviceId => "fakepc";
    public string Secret => "fakepc-secret-0123456789";
    public string Name => "FakePC";
    public bool Paired { get; set; } = true;
    public void Save() { }
    public void ResetPairing() { }
}

sealed class FakeExecutor : ICommandExecutor
{
    static readonly HashSet<string> Writes = new() { "shell", "type", "tap", "batch" };
    readonly object _gate = new();
    readonly List<string> _doc = new();

    public JsonNode Execute(string cmd, JsonObject args) => Pipeline.Execute(cmd, args, Writes, Run);

    static byte[] Bytes(int size, int seed) { var b = new byte[size]; new Random(seed).NextBytes(b); return b; }

    JsonNode Run(string cmd, JsonObject a, string agent)
    {
        int I(string k, int d) => a[k] is JsonValue v && v.TryGetValue<int>(out var x) ? x : d;
        var delay = I("delay_ms", 0);
        if (delay > 0) Thread.Sleep(delay);
        switch (cmd)
        {
            case "status": return new JsonObject { ["name"] = "FakePC", ["paused"] = false, ["agent"] = agent };
            case "plan": Agents.SetPlan(agent, null, a["doing"]?.GetValue<string>(), null, null, null); return new JsonObject { ["ok"] = true };
            case "board": return Agents.BoardJson(agent);
            case "screenshot":
            {
                var bytes = Bytes(I("size", 62000), I("size", 62000));
                return new JsonObject
                {
                    ["format"] = "jpeg", ["bytes"] = bytes.Length, ["chunks"] = 1,
                    ["sha256"] = BigStore.Hex(SHA256.HashData(bytes)), ["base64"] = Convert.ToBase64String(bytes),
                };
            }
            case "screen":
                return new JsonObject { ["window"] = "Fake", ["lines"] = new JsonArray(Enumerable.Range(1, I("lines", 300))
                    .Select(i => (JsonNode)$"@e{i} [button] \"Button number {i} of {agent}\" tap").ToArray()) };
            case "shell":
            case "type":
            {
                var window = a["window"]?.GetValue<string>() ?? "doc";
                WindowLeases.Claim(window.GetHashCode(), agent, window);
                lock (_gate) _doc.Add($"{agent}|{cmd}|{a["text"]?.GetValue<string>() ?? a["command"]?.GetValue<string>()}");
                return new JsonObject { ["exit_code"] = 0, ["stdout"] = new string('o', I("size", 16000)), ["by"] = agent };
            }
            case "doc":
                lock (_gate) return new JsonObject { ["lines"] = new JsonArray(_doc.Select(x => (JsonNode)x).ToArray()) };
            case "batch":
            {
                var results = new JsonArray();
                foreach (var st in (a["steps"] as JsonArray)!)
                {
                    var sa = (st!["args"] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject();
                    sa["_agent"] = agent;
                    var r = Execute(st["cmd"]!.GetValue<string>(), sa);
                    results.Add(new JsonObject { ["cmd"] = st["cmd"]!.GetValue<string>(), ["ok"] = true, ["result"] = r });
                }
                return new JsonObject { ["ok"] = true, ["results"] = results };
            }
            default: throw new CommandError("unknown_cmd", cmd);
        }
    }
}
