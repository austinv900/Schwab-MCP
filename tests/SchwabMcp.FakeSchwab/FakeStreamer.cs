using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace SchwabMcp.FakeSchwab;

/// <summary>The streaming service: login, subscriptions, snapshots and pushed updates.</summary>
public sealed class FakeStreamer(FakeState state)
{
    private sealed class Session(WebSocket socket)
    {
        public WebSocket Socket { get; } = socket;
        public string? User { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public ConcurrentDictionary<string, ConcurrentDictionary<string, bool>> Keys { get; } = new();
    }

    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();
    /// <summary>What a new subscription immediately receives, by service and key. Services without an entry stay silent.</summary>
    public ConcurrentDictionary<(string Service, string Key), JsonObject> Snapshots { get; } = new();
    public ConcurrentDictionary<string, int> RejectedServices { get; } = new();
    public ConcurrentQueue<(string? User, string Service, string Command, string Keys)> Requests { get; } = new();
    public int Connections => _sessions.Count;
    public int TotalLogins;
    public bool RefuseLogins { get; set; }

    public async Task HandleAsync(WebSocket socket)
    {
        var id = Guid.NewGuid();
        var session = _sessions[id] = new Session(socket);
        try
        {
            var buffer = new byte[64 * 1024];
            while (socket.State == WebSocketState.Open)
            {
                using var text = new MemoryStream();
                WebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer, default);
                    if (part.MessageType == WebSocketMessageType.Close)
                    {
                        if (socket.State == WebSocketState.CloseReceived) await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, default);
                        return;
                    }
                    text.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);
                foreach (var request in (JsonArray)JsonNode.Parse(text.ToArray())!["requests"]!) await RespondAsync(session, request!);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException) { }
        finally { _sessions.TryRemove(id, out _); }
    }

    private async Task RespondAsync(Session session, JsonNode request)
    {
        string service = (string)request["service"]!, command = (string)request["command"]!;
        var p = request["parameters"] as JsonObject;
        var keys = p?["keys"]?.ToString() ?? "";
        var (user, code) = (session.User, 0);
        if (command == "LOGIN")
        {
            session.User = state.AccessTokens.TryGetValue(p!["Authorization"]!.ToString(), out var u) && u.CustomerId == (string?)request["SchwabClientCustomerId"] ? u.Name : null;
            if (session.User is null || RefuseLogins) code = 3; else Interlocked.Increment(ref TotalLogins);
        }
        else if (session.User is null) code = 20;
        else if (RejectedServices.TryGetValue(service, out var rejection)) code = rejection;
        else if (command == "SUBS" && keys.Length == 0) code = 22;

        // Stored before anyone can see the answer, so that an update sent right afterwards arrives.
        if (code == 0 && command is ("SUBS" or "ADD" or "UNSUBS"))
        {
            var set = session.Keys.GetOrAdd(service, _ => new());
            if (command == "SUBS") set.Clear(); // SUBS replaces the whole list
            foreach (var k in keys.Split(',')) { if (command == "UNSUBS") set.TryRemove(k, out _); else set[k] = true; }
        }
        Requests.Enqueue((user, service, command, keys));
        await SendAsync(session, new JsonObject
        {
            ["response"] = new JsonArray(new JsonObject
            {
                ["service"] = service, ["command"] = command, ["requestid"] = request["requestid"]!.DeepClone(), ["timestamp"] = 0,
                ["content"] = new JsonObject { ["code"] = code, ["msg"] = code == 0 ? "ok" : "failed" },
            }),
        });
        if (code != 0 || command is not ("SUBS" or "ADD")) return;
        foreach (var key in keys.Split(','))
            if (Snapshots.TryGetValue((service, key), out var snapshot)) await SendAsync(session, Data(service, key, snapshot));
    }

    private static JsonObject Data(string service, string key, JsonObject fields)
    {
        var content = (JsonObject)fields.DeepClone();
        content["key"] = key;
        return new JsonObject { ["data"] = new JsonArray(new JsonObject { ["service"] = service, ["command"] = "SUBS", ["timestamp"] = 0, ["content"] = new JsonArray(content) }) };
    }

    /// <summary>Sends an update to one user's streams that subscribed to this key.</summary>
    public async Task PushAsync(string user, string service, string key, JsonObject fields)
    {
        foreach (var s in _sessions.Values.Where(s => s.User == user && s.Keys.TryGetValue(service, out var k) && k.ContainsKey(key)))
            await SendAsync(s, Data(service, key, fields));
    }

    public async Task SendRawAsync(string text)
    {
        foreach (var s in _sessions.Values) await SendAsync(s, text);
    }

    public async Task DropAllAsync()
    {
        foreach (var s in _sessions.Values)
        {
            try { s.Socket.Abort(); }
            catch (ObjectDisposedException) { } // it was closing by itself at this moment
        }
        await Task.Yield();
    }

    private static Task SendAsync(Session s, JsonNode message) => SendAsync(s, message.ToJsonString());

    private static async Task SendAsync(Session s, string text)
    {
        await s.Gate.WaitAsync();
        try { await s.Socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, default); }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { }
        finally { s.Gate.Release(); }
    }
}
