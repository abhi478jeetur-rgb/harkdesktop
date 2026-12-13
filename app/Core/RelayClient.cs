using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace HarkDesktop;

// Relay ko PC ki pehchan chahiye (Config deta hai; test me nakli).
public interface IRelayIdentity
{
    string Relay { get; }
    string DeviceId { get; }
    string Secret { get; }
    string Name { get; }
    bool Paired { get; set; }
    void Save();
    void ResetPairing();
}

public interface ICommandExecutor
{
    JsonNode Execute(string cmd, JsonObject args);
}

// Relay se WebSocket judav (HarkPhone wala hi relay, kind=desktop).
// Pehli baar pair code ke saath, phir hello se. Gir jaye to khud judta hai.
//
// v0.6: command ek ke baad ek nahi, saath-saath chalte hain (16 tak). Pehle
// receive loop har command ke khatam hone ka intezaar karta tha — ek agent ka
// 30 s ka shell baaki 4 agent ke chhote command (aur tukde) ko rok deta tha,
// relay timeout hota tha aur helper ko "Remote end closed" milta tha.
public sealed class RelayClient
{
    private readonly IRelayIdentity _cfg;
    private readonly ICommandExecutor _handler;
    private readonly SemaphoreSlim _parallel = new(16, 16);
    private int _inFlight;
    public int InFlight => Volatile.Read(ref _inFlight);
    public int MaxSeenInFlight;
    private readonly Action<string> _onState; // tray haalat: pending/paired/offline/paused...
    private ClientWebSocket? _socket;
    private CancellationTokenSource _cts = new();
    // Ek samay ek hi send: ping aur jawab takrayein to WebSocket
    // "dusra send chal raha hai" bolkar jawab gira deta tha.
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private string? _pairCode;

    public RelayClient(IRelayIdentity cfg, ICommandExecutor handler, Action<string> onState)
    {
        _cfg = cfg;
        _handler = handler;
        _onState = onState;
    }

    public string? PairCode => _pairCode;

    public void Start() => _ = Task.Run(RunLoop);

    public void Restart()
    {
        _cts.Cancel();
        _cts = new CancellationTokenSource();
        Start();
    }

    private string WsUrl()
    {
        var relay = _cfg.Relay.TrimEnd('/');
        if (relay.StartsWith("https://")) relay = "wss://" + relay[8..];
        else if (relay.StartsWith("http://")) relay = "ws://" + relay[7..];
        return relay + "/device";
    }

    private async Task RunLoop()
    {
        var token = _cts.Token;
        var delaySeconds = 2;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await ConnectOnce(token);
                delaySeconds = 2;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                Log.Write($"relay judav toota: {e.Message}");
                _onState("offline");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(delaySeconds), token); }
            catch (OperationCanceledException) { return; }
            delaySeconds = Math.Min(delaySeconds * 2, 60);
        }
    }

    private async Task ConnectOnce(CancellationToken token)
    {
        using var socket = new ClientWebSocket();
        _socket = socket;
        await socket.ConnectAsync(new Uri(WsUrl()), token);

        JsonObject first;
        if (_cfg.Paired)
        {
            first = Identity("hello");
        }
        else
        {
            _pairCode = Random.Shared.Next(0, 1_000_000).ToString("D6");
            first = Identity("pair");
            first["code"] = _pairCode;
            _onState("pending");
            Log.Write("pair code bana, claim ka intezaar");
        }
        await Send(socket, first, token);

        using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        _ = PingLoop(socket, pingCts.Token);
        try
        {
            var buffer = new byte[64 * 1024];
            var message = new StringBuilder();
            while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, token);
                if (result.MessageType == WebSocketMessageType.Close) break;
                message.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                if (!result.EndOfMessage) continue;
                var text = message.ToString();
                message.Clear();
                await HandleMessage(socket, text, token);
            }
        }
        finally
        {
            pingCts.Cancel();
            _socket = null;
        }
    }

    private JsonObject Identity(string type) => new()
    {
        ["type"] = type,
        ["device_id"] = _cfg.DeviceId,
        ["secret"] = _cfg.Secret,
        ["name"] = _cfg.Name,
        ["kind"] = "desktop",
        ["os"] = "Windows " + Environment.OSVersion.Version,
    };

    private async Task PingLoop(ClientWebSocket socket, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                await Task.Delay(TimeSpan.FromSeconds(25), token);
                await Send(socket, new JsonObject { ["type"] = "ping" }, token);
            }
        }
        catch { /* judav toota, mukhya loop sambhalega */ }
    }

    private async Task Send(ClientWebSocket socket, JsonObject obj, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(obj.ToJsonString());
        await _sendGate.WaitAsync(token);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, token);
        }
        finally { _sendGate.Release(); }
    }

    // Command ka jawab pakka bhejo: ek baar atke to do baar aur koshish,
    // jab tak socket zinda hai. Jawab girna sabse buri khamoshi hai.
    private async Task SendReply(ClientWebSocket socket, JsonObject reply, CancellationToken token)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Send(socket, reply, token);
                return;
            }
            catch (Exception e) when (attempt < 3
                && socket.State == WebSocketState.Open
                && !token.IsCancellationRequested)
            {
                Log.Write($"jawab bhejna atka (koshish {attempt}): {e.Message}");
                await Task.Delay(300 * attempt, token);
            }
        }
    }

    private async Task HandleMessage(ClientWebSocket socket, string text, CancellationToken token)
    {
        JsonObject? msg;
        try { msg = JsonNode.Parse(text) as JsonObject; }
        catch { return; }
        if (msg == null) return;

        var type = msg["type"]?.GetValue<string>();
        switch (type)
        {
            case "paired":
            case "hello_ok":
                _cfg.Paired = true;
                _cfg.Save();
                _pairCode = null;
                _onState("paired");
                Log.Write("relay se jud gaya");
                return;
            case "pair_pending":
                _onState("pending");
                return;
            case "unpaired":
                _cfg.ResetPairing();
                _onState("pending");
                Log.Write("jodi tod di gayi, naya code banega");
                throw new InvalidOperationException("unpaired");
            case "pong":
            case "replaced":
                return;
            case "error":
                Log.Write($"relay galti: {msg["code"]} {msg["error"]}");
                if (msg["code"]?.GetValue<string>() is "not_paired" or "bad_secret")
                {
                    _cfg.Paired = false;
                    _cfg.Save();
                    throw new InvalidOperationException("dobara pair chahiye");
                }
                return;
        }

        // Command: {id, cmd, args} — alag kaam par, receive loop agla
        // message turant padhta hai (saath-saath command).
        var id = msg["id"]?.GetValue<string>();
        var cmd = msg["cmd"]?.GetValue<string>();
        if (id == null || cmd == null) return;
        var args = msg["args"] as JsonObject ?? new JsonObject();
        _ = Task.Run(() => RunCommand(socket, id, cmd, args, token));
    }

    private async Task RunCommand(ClientWebSocket socket, string id, string cmd, JsonObject args, CancellationToken token)
    {
        try { await _parallel.WaitAsync(token); }
        catch (OperationCanceledException) { return; }
        var now = Interlocked.Increment(ref _inFlight);
        if (now > MaxSeenInFlight) MaxSeenInFlight = now;
        var piecesFlag = args["_pieces"]?.DeepClone(); // Execute ise hata deta hai
        JsonObject reply;
        try
        {
            // Lamba chalne wala command apne thread par (thread-pool bhookha na ho).
            var result = await Task.Factory.StartNew(() => _handler.Execute(cmd, args), token,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            reply = new JsonObject { ["id"] = id, ["ok"] = true, ["result"] = result };
        }
        catch (CommandError e)
        {
            var data = e.Data2?.DeepClone() as JsonObject ?? new JsonObject();
            data["code"] = e.Code;
            reply = new JsonObject
            {
                ["id"] = id, ["ok"] = false,
                ["error"] = $"[{e.Code}] {e.Message}",
                ["result"] = BigStore.MaybeWrap(data, piecesFlag),
            };
        }
        catch (OperationCanceledException) { Interlocked.Decrement(ref _inFlight); _parallel.Release(); return; }
        catch (Exception e)
        {
            Log.Write($"command fail ({cmd}): {e}");
            reply = new JsonObject { ["id"] = id, ["ok"] = false, ["error"] = e.Message };
        }
        Interlocked.Decrement(ref _inFlight);
        _parallel.Release();
        try { await SendReply(socket, reply, token); }
        catch (Exception e) { Log.Write($"jawab nahi gaya ({cmd}): {e.Message}"); }
    }

}
