using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace TransparentTwitchChatWPF.Platforms;

/// <summary>
/// Reads a Kick channel's public chat anonymously.
///
/// Kick moved its chat from Pusher to a Centrifugo server in 2026. The flow is:
///   1. GET  kick.com/api/v2/channels/{slug}                       -> channel id + chatroom id
///   2. POST web.kick.com/api/v1/realtime/channels/{id}/chat/connection -> websocket url
///   3. POST web.kick.com/api/v1/realtime/auth/connection           -> guest token
///   4. websocket: connect{token}, subscribe{"chatrooms.{chatroomId}.v2"}
/// Publications carry {"event": "App\\Events\\ChatMessageEvent", "data": "{json}"}.
/// </summary>
public sealed class KickChatClient : IDisposable
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36";

    private static readonly Regex EmoteRegex = new(@"\[emote:(\d+):([^\]]*)\]", RegexOptions.Compiled);

    private readonly string _slug;
    private readonly ILogger _logger;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();
    private readonly string _clientId = "ttco-" + Guid.NewGuid().ToString("N");
    private int _commandId;

    public event Action<PlatformChatMessage> MessageReceived;
    public event Action<PlatformStatus> StatusChanged;

    public KickChatClient(string channelSlug, ILogger logger)
    {
        _slug = channelSlug.Trim().TrimStart('@').ToLowerInvariant();
        _logger = logger;
        _http = new HttpClient();
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _http.DefaultRequestHeaders.Add("Origin", "https://kick.com");
        _http.DefaultRequestHeaders.Add("Accept", "application/json");
    }

    public void Start() => _ = RunAsync(_cts.Token);

    private async Task RunAsync(CancellationToken ct)
    {
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Report("connecting", $"canal {_slug}", attempt == 0);
                await ConnectOnceAsync(ct);
                attempt = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                attempt++;
                _logger.LogWarning(ex, "Kick chat connection failed for {Slug}", _slug);
                Report("error", ex.Message, attempt == 1);
            }

            if (ct.IsCancellationRequested) break;
            // Back off: 3s, 6s, 12s ... up to 60s
            var delay = TimeSpan.FromSeconds(Math.Min(60, 3 * Math.Pow(2, Math.Min(attempt, 5))));
            try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { break; }
        }
        Report("disconnected", "", false);
    }

    private async Task ConnectOnceAsync(CancellationToken ct)
    {
        // 1. Resolve the channel
        using var channelDoc = await GetJsonAsync($"https://kick.com/api/v2/channels/{Uri.EscapeDataString(_slug)}", ct);
        var channel = channelDoc.RootElement;
        long channelId = channel.GetProperty("id").GetInt64();
        long chatroomId = channel.GetProperty("chatroom").GetProperty("id").GetInt64();

        // 2. Websocket url
        var connBody = new
        {
            client = new { id = _clientId, type = "web" },
            capabilities = new { accepted_providers = new[] { new { provider = "centrifugo" } } }
        };
        using var connDoc = await PostJsonAsync(
            $"https://web.kick.com/api/v1/realtime/channels/{channelId}/chat/connection", connBody, ct);
        string wsUrl = null;
        foreach (var c in connDoc.RootElement.GetProperty("data").GetProperty("connections").EnumerateArray())
        {
            if (c.GetProperty("provider").GetString() == "centrifugo")
                wsUrl = c.GetProperty("credentials").GetProperty("url").GetString();
        }
        if (string.IsNullOrEmpty(wsUrl))
            throw new InvalidOperationException("Kick não retornou servidor de chat.");

        // 3. Guest token
        string token = await GetTokenAsync(ct);

        // 4. Websocket
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", "https://kick.com");
        ws.Options.SetRequestHeader("User-Agent", UserAgent);
        await ws.ConnectAsync(new Uri(wsUrl), ct);

        await SendAsync(ws, new { id = NextId(), connect = new { token, name = "js" } }, ct);
        await SendAsync(ws, new { id = NextId(), subscribe = new { channel = $"chatrooms.{chatroomId}.v2" } }, ct);
        Report("connected", $"canal {_slug}", true);

        using var refreshCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = new byte[64 * 1024];
        var sb = new StringBuilder();

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            sb.Clear();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                    throw new WebSocketException($"Kick fechou a conexão ({ws.CloseStatusDescription}).");
                sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            } while (!result.EndOfMessage);

            foreach (var line in sb.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries))
                await HandleFrameAsync(ws, line, refreshCts, ct);
        }
    }

    private async Task HandleFrameAsync(ClientWebSocket ws, string frame, CancellationTokenSource refreshCts, CancellationToken ct)
    {
        if (frame == "{}")
        {
            // Server ping -> pong
            await SendRawAsync(ws, "{}", ct);
            return;
        }

        using var doc = JsonDocument.Parse(frame);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out var err))
            throw new InvalidOperationException($"Kick: {err}");

        if (root.TryGetProperty("connect", out var connect) &&
            connect.TryGetProperty("ttl", out var ttlEl) && ttlEl.TryGetInt32(out int ttl) && ttl > 0)
        {
            // Guest tokens expire (about 45 min); refresh shortly before.
            _ = RefreshTokenLaterAsync(ws, TimeSpan.FromSeconds(Math.Max(30, ttl - 60)), refreshCts.Token);
            return;
        }

        if (root.TryGetProperty("refresh", out var refresh) &&
            refresh.TryGetProperty("ttl", out var rttlEl) && rttlEl.TryGetInt32(out int rttl) && rttl > 0)
        {
            _ = RefreshTokenLaterAsync(ws, TimeSpan.FromSeconds(Math.Max(30, rttl - 60)), refreshCts.Token);
            return;
        }

        if (!root.TryGetProperty("push", out var push) ||
            !push.TryGetProperty("pub", out var pub) ||
            !pub.TryGetProperty("data", out var envelope))
            return;

        string evt = envelope.TryGetProperty("event", out var e) ? e.GetString() : null;
        if (evt == null || !envelope.TryGetProperty("data", out var dataEl)) return;

        // data is a JSON string inside the envelope
        using var data = dataEl.ValueKind == JsonValueKind.String
            ? JsonDocument.Parse(dataEl.GetString() ?? "{}")
            : JsonDocument.Parse(dataEl.GetRawText());

        switch (evt)
        {
            case @"App\Events\ChatMessageEvent":
                var msg = ParseChatMessage(data.RootElement);
                if (msg != null) MessageReceived?.Invoke(msg);
                break;

            case @"App\Events\MessageDeletedEvent":
                if (data.RootElement.TryGetProperty("message", out var deleted) &&
                    deleted.TryGetProperty("id", out var delId))
                {
                    MessageReceived?.Invoke(new PlatformChatMessage
                    {
                        Platform = "kick",
                        Kind = "delete",
                        Id = delId.GetString() ?? "",
                        User = "-"
                    });
                }
                break;
        }
    }

    internal static PlatformChatMessage ParseChatMessage(JsonElement d)
    {
        if (!d.TryGetProperty("sender", out var sender)) return null;
        string content = d.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(content)) return null;

        var msg = new PlatformChatMessage
        {
            Platform = "kick",
            Id = d.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
            User = sender.TryGetProperty("username", out var u) ? u.GetString() ?? "" : "",
            UserId = sender.TryGetProperty("id", out var uid) ? uid.ToString() : "",
        };

        if (sender.TryGetProperty("identity", out var identity))
        {
            if (identity.TryGetProperty("color", out var color) && color.ValueKind == JsonValueKind.String)
                msg.Color = color.GetString() ?? "";

            if (identity.TryGetProperty("badges", out var badges) && badges.ValueKind == JsonValueKind.Array)
            {
                foreach (var b in badges.EnumerateArray())
                {
                    string type = b.TryGetProperty("type", out var t) ? t.GetString() : "";
                    if (type == "moderator" || type == "broadcaster") msg.IsMod = true;
                }
            }
        }

        msg.Runs = ToRuns(content);
        return msg;
    }

    /// <summary>Splits "hi [emote:123:name] there" into text and image runs.</summary>
    internal static List<object> ToRuns(string content)
    {
        var runs = new List<object>();
        int last = 0;
        foreach (Match m in EmoteRegex.Matches(content))
        {
            if (m.Index > last) runs.Add(PlatformChatMessage.TextRun(content.Substring(last, m.Index - last)));
            runs.Add(PlatformChatMessage.ImageRun($"https://files.kick.com/emotes/{m.Groups[1].Value}/fullsize"));
            last = m.Index + m.Length;
        }
        if (last < content.Length) runs.Add(PlatformChatMessage.TextRun(content.Substring(last)));
        return runs;
    }

    private async Task RefreshTokenLaterAsync(ClientWebSocket ws, TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
            string token = await GetTokenAsync(ct);
            if (ws.State == WebSocketState.Open)
                await SendAsync(ws, new { id = NextId(), refresh = new { token } }, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Kick token refresh failed; the connection will be re-created.");
            try { ws.Abort(); } catch { }
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        using var tokenDoc = await PostJsonAsync(
            "https://web.kick.com/api/v1/realtime/auth/connection", new { client_id = _clientId }, ct);
        return tokenDoc.RootElement.GetProperty("data").GetProperty("token").GetString();
    }

    private int NextId() => Interlocked.Increment(ref _commandId);

    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private Task SendAsync(ClientWebSocket ws, object payload, CancellationToken ct) =>
        SendRawAsync(ws, JsonSerializer.Serialize(payload), ct);

    private async Task SendRawAsync(ClientWebSocket ws, string text, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);
        }
        finally { _sendLock.Release(); }
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException($"Canal da Kick \"{_slug}\" não encontrado.");
        resp.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
    }

    private async Task<JsonDocument> PostJsonAsync(string url, object body, CancellationToken ct)
    {
        using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(url, content, ct);
        resp.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
    }

    private void Report(string state, string detail, bool notify) =>
        StatusChanged?.Invoke(new PlatformStatus { Platform = "kick", State = state, Detail = detail, Notify = notify });

    public void Dispose()
    {
        _cts.Cancel();
        _http.Dispose();
    }
}
