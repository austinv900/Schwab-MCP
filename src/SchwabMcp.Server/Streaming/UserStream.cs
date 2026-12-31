using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using SchwabMcp.Server.Analysis;
using SchwabMcp.Server.Api;
using SchwabMcp.Server.Auth;

namespace SchwabMcp.Server.Streaming;

public sealed record BookSide(decimal Price, decimal Size, int? Orders);
public sealed record Book(IReadOnlyList<BookSide> Bids, IReadOnlyList<BookSide> Asks, DateTimeOffset? Time, DateTimeOffset Received);
public sealed record Headline(string Id, DateTimeOffset? Time, string Title, string? Source, string[] Symbols, bool Hot);
public sealed record ActivityEvent(DateTimeOffset Received, string Type, string? Account, JsonNode? Data);

/// <summary>One user's connection to Schwab's streaming service, with the latest data it delivered.</summary>
public sealed class UserStream(string userId, SchwabHttp http, SchwabLogin login, TimeProvider time, ILogger logger) : IAsyncDisposable
{
    private const int MaxMessage = 4 * 1024 * 1024, MaxKeys = 50, MaxHeadlines = 500, MaxEvents = 200, MaxCandles = 1500, MaxReconnects = 5;
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);

    private sealed record Info(Uri Url, string CustomerId, string CorrelId, string Channel, string FunctionId);
    private sealed record Subscription(string Fields, List<string> Keys);

    private readonly SemaphoreSlim _gate = new(1, 1), _sending = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<int>> _answers = new();
    private readonly Dictionary<string, Subscription> _subscriptions = [];
    private readonly CancellationTokenSource _closing = new();
    private volatile TaskCompletionSource _news = NewSignal();
    private ClientWebSocket? _socket;
    /// <summary>The last connection that was fully set up. Only losing that one starts a reconnect, or failed attempts would multiply.</summary>
    private volatile ClientWebSocket? _established;
    private Info? _info;
    private Task _reader = Task.CompletedTask;
    private int _nextId;

    // Written by the reader and read by tools, always under the lock.
    private readonly Lock _data = new();
    private readonly Dictionary<string, Book> _books = [];
    private readonly Dictionary<string, SortedDictionary<DateTimeOffset, Candle>> _charts = [];
    private readonly Dictionary<string, Headline> _headlines = [];
    private readonly List<ActivityEvent> _events = [];

    public DateTimeOffset LastUsed { get; private set; } = time.GetUtcNow();
    public DateTimeOffset? ListeningSince { get; private set; }
    /// <summary>When the connection last dropped. Schwab doesn't repeat the account events of such a gap.</summary>
    public DateTimeOffset? Interrupted { get; private set; }
    public bool Connected => _socket?.State == WebSocketState.Open;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // ---------- For tools ----------

    public Book? BookOf(string symbol) { lock (_data) return _books.GetValueOrDefault(symbol); }
    public List<Headline> Headlines() { lock (_data) return [.. _headlines.Values]; }
    public List<Candle> Chart(string symbol) { lock (_data) return _charts.TryGetValue(symbol, out var c) ? [.. c.Values] : []; }
    public List<ActivityEvent> Events() { lock (_data) return [.. _events]; }

    /// <summary>Waits until data is there, or gives up quietly: many services stay silent while markets are closed.</summary>
    public async Task WaitAsync(Func<bool> ready, TimeSpan limit, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _closing.Token);
        timeout.CancelAfter(limit);
        while (true)
        {
            var signal = _news;
            if (ready()) return;
            try { await signal.Task.WaitAsync(timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return; }
            finally { LastUsed = time.GetUtcNow(); }
        }
    }

    public async Task SubscribeAsync(string service, IReadOnlyCollection<string> keys, string fields, CancellationToken ct)
    {
        LastUsed = time.GetUtcNow();
        await _gate.WaitAsync(ct);
        try
        {
            if (!Connected) await ConnectAsync(ct);
            var known = _subscriptions.GetValueOrDefault(service);
            if (known is not null && keys.All(known.Keys.Contains)) return;
            // Sending the whole list replaces the old one, which works for every service. Not all of them support adding.
            var all = (known?.Keys ?? []).Except(keys).Concat(keys).TakeLast(MaxKeys).ToList();
            await SubscribeNowAsync(service, new Subscription(fields, all), ct);
        }
        finally { _gate.Release(); }
    }

    public async Task ListenToAccountAsync(CancellationToken ct)
    {
        LastUsed = time.GetUtcNow();
        await _gate.WaitAsync(ct);
        try
        {
            if (!Connected) await ConnectAsync(ct);
            if (_subscriptions.ContainsKey("ACCT_ACTIVITY")) return;
            await SubscribeNowAsync("ACCT_ACTIVITY", new Subscription("0,1,2,3", [_info!.CorrelId]), ct);
            ListeningSince ??= time.GetUtcNow();
        }
        finally { _gate.Release(); }
    }

    // ---------- Connection ----------

    private async Task SubscribeNowAsync(string service, Subscription s, CancellationToken ct)
    {
        var code = await AskAsync(service, "SUBS", new JsonObject { ["keys"] = string.Join(',', s.Keys), ["fields"] = s.Fields }, ct);
        if (code != 0) _subscriptions.Remove(service);
        if (code != 0) throw new SchwabApiException(code == 11 ? "This Schwab streaming service isn't available right now." : $"Schwab refused the streaming request (code {code}).");
        _subscriptions[service] = s;
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        var json = (await http.SendAsync(userId, HttpMethod.Get, "/trader/v1/userPreference", null, null, ct)).Json;
        var info = _info = ReadInfo(json);
        var token = await login.GetAccessTokenAsync(userId, null, ct);
        var socket = new ClientWebSocket();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _closing.Token);
        timeout.CancelAfter(AnswerTimeout);
        try { await socket.ConnectAsync(info.Url, timeout.Token); }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new SchwabApiException("Could not connect to Schwab's streaming service. Try again shortly.", inner: ex);
        }
        _socket = socket;
        _reader = Task.Run(() => ReadAsync(socket), CancellationToken.None);
        int code;
        try
        {
            code = await AskAsync("ADMIN", "LOGIN", new JsonObject { ["Authorization"] = token, ["SchwabClientChannel"] = info.Channel, ["SchwabClientFunctionId"] = info.FunctionId }, ct);
            if (code != 0) throw new SchwabApiException($"Schwab's streaming service refused the login (code {code}).");
            foreach (var (service, s) in _subscriptions.ToList())
            {
                try { await SubscribeNowAsync(service, s, ct); }
                // One refused service must not keep the others from coming back.
                catch (SchwabApiException ex) when (!_subscriptions.ContainsKey(service)) { logger.LogInformation("{Service} was not resumed: {Reason}", service, ex.Message); }
            }
        }
        catch { socket.Abort(); throw; }
        _established = socket;
    }

    private static Info ReadInfo(JsonNode json)
    {
        var node = (json is JsonArray a ? a.FirstOrDefault() : json).Items("streamerInfo").FirstOrDefault();
        if (node.Str("streamerSocketUrl") is not { } url || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new SchwabApiException("Schwab gave no streaming details for this login.");
        // The access token is sent over this connection.
        if (uri.Scheme != "wss" && !(uri.Scheme == "ws" && uri.IsLoopback)) throw new SchwabApiException("Schwab's streaming address isn't encrypted, so it was not used.");
        return new Info(uri, node.Str("schwabClientCustomerId") ?? "", node.Str("schwabClientCorrelId") ?? "", node.Str("schwabClientChannel") ?? "", node.Str("schwabClientFunctionId") ?? "");
    }

    private async Task<int> AskAsync(string service, string command, JsonObject parameters, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var answer = _answers[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var text = new JsonObject
        {
            ["requests"] = new JsonArray(new JsonObject
            {
                ["service"] = service, ["command"] = command, ["requestid"] = id, ["SchwabClientCustomerId"] = _info!.CustomerId, ["SchwabClientCorrelId"] = _info.CorrelId, ["parameters"] = parameters,
            }),
        }.ToJsonString();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _closing.Token);
        timeout.CancelAfter(AnswerTimeout);
        try
        {
            await _sending.WaitAsync(timeout.Token);
            try { await _socket!.SendAsync(System.Text.Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, timeout.Token); }
            finally { _sending.Release(); }
            return await answer.Task.WaitAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new SchwabApiException("Schwab's streaming service did not answer. Try again shortly.", inner: ex);
        }
        finally { _answers.TryRemove(id, out _); }
    }

    private async Task ReadAsync(ClientWebSocket socket)
    {
        var buffer = new byte[32 * 1024];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer.AsMemory(), _closing.Token);
                    if (part.MessageType == WebSocketMessageType.Close) return;
                    if (message.Length + part.Count > MaxMessage) { logger.LogWarning("A streaming message was too large"); return; }
                    message.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);
                try { Handle(JsonNode.Parse(message.ToArray())); }
                // One odd message must not end the stream.
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException or OverflowException) { logger.LogWarning("Skipped a streaming message that could not be read ({Reason})", ex.GetType().Name); }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException) { }
        finally
        {
            socket.Dispose();
            if (!_closing.IsCancellationRequested && ListeningSince is not null) Interrupted = time.GetUtcNow();
            // An old order book is worse than none. News and account events stay true.
            lock (_data) _books.Clear();
            foreach (var a in _answers.Values) a.TrySetException(new IOException("The connection was closed."));
            if (ReferenceEquals(socket, _established) && !_closing.IsCancellationRequested) _ = Task.Run(ReconnectAsync, CancellationToken.None);
        }
    }

    /// <summary>Keeps listening after a dropped connection, so account events are missed as briefly as possible.</summary>
    private async Task ReconnectAsync()
    {
        for (var attempt = 0; attempt < MaxReconnects; attempt++)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * Math.Pow(3, attempt)), _closing.Token);
                await _gate.WaitAsync(_closing.Token);
                try
                {
                    if (Connected || _subscriptions.Count == 0) return;
                    await ConnectAsync(_closing.Token);
                    logger.LogInformation("Streaming reconnected");
                    return;
                }
                finally { _gate.Release(); }
            }
            catch (SignedOutException) { return; }
            catch (SchwabApiException ex) { logger.LogInformation("Streaming could not reconnect: {Reason}", ex.Message); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
        }
    }

    // ---------- Messages ----------

    private void Handle(JsonNode? message)
    {
        foreach (var r in message.Items("response"))
            if (r.Str("requestid") is { } id && _answers.TryGetValue(id, out var answer)) answer.TrySetResult((int)(r["content"].Dec("code") ?? -1));
        var changed = false;
        foreach (var d in message.Items("data"))
            foreach (var item in d.Items("content"))
                lock (_data) changed |= Store(d.Str("service"), item);
        if (changed) Interlocked.Exchange(ref _news, NewSignal()).TrySetResult();
    }

    private bool Store(string? service, JsonObject item)
    {
        var now = time.GetUtcNow();
        var key = item.Str("key") ?? "";
        switch (service)
        {
            case "NYSE_BOOK" or "NASDAQ_BOOK" or "OPTIONS_BOOK":
                List<BookSide> Side(string field) => [.. item.Items(field).Where(l => l.Dec("0") is not null).Select(l => new BookSide(l.Dec("0")!.Value, l.Dec("1") ?? 0, (int?)l.Dec("2")))];
                _books[key] = new Book([.. Side("2").OrderByDescending(l => l.Price)], [.. Side("3").OrderBy(l => l.Price)], item.Millis("1"), now);
                return true;
            case "CHART_FUTURES":
                if (item.Millis("1") is not { } at || item.Dec("5") is not { } close) return false;
                var chart = _charts.TryGetValue(key, out var c) ? c : _charts[key] = [];
                chart[at] = new Candle(at, item.Dec("2") ?? close, item.Dec("3") ?? close, item.Dec("4") ?? close, close, item.Dec("6") ?? 0);
                if (chart.Count > MaxCandles) chart.Remove(chart.Keys.First());
                return true;
            case "NEWS_HEADLINE":
                if (item.Str("2") is not { } id || item.Str("4") is not { } title) return false;
                // Subscribing again repeats recent headlines, and one story can arrive for several symbols.
                var symbols = (item.Str("7") ?? "").Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries).Append(key).Concat(_headlines.GetValueOrDefault(id)?.Symbols ?? []).Where(s => s.Length > 0).Distinct().ToArray();
                _headlines[id] = new Headline(id, item.Millis("1"), title, item.Str("9"), symbols, item.Str("8") is "true" or "True" or "1" or "Y");
                if (_headlines.Count > MaxHeadlines) _headlines.Remove(_headlines.Values.MinBy(h => h.Time)!.Id);
                return true;
            case "ACCT_ACTIVITY":
                // The first message only confirms the subscription.
                if (item.Str("2") is not { } type || type == "SUBSCRIBED") return false;
                var account = item.Str("1");
                var text = item.Str("3");
                if (account is { Length: > 4 }) text = text?.Replace(account, JsonShaping.Mask(account), StringComparison.Ordinal);
                JsonNode? data = null;
                if (text is not null) try { data = JsonShaping.Prune(JsonNode.Parse(text)); } catch (JsonException) { data = text; }
                _events.Add(new ActivityEvent(now, type, account is null ? null : JsonShaping.Mask(account), data));
                if (_events.Count > MaxEvents) _events.RemoveAt(0);
                return true;
            default:
                return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_closing.IsCancellationRequested) return;
        await _closing.CancelAsync();
        try { _socket?.Abort(); } catch (ObjectDisposedException) { }
        await _reader;
    }
}
