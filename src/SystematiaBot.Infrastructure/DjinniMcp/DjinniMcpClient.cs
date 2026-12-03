using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SystematiaBot.Infrastructure.DjinniMcp;

public sealed record McpTool(string Name, string? Description, JsonElement InputSchema);

/// <summary>
/// A minimal MCP client for Djinni's server: JSON-RPC 2.0 over "Streamable HTTP".
/// Every call is one POST; the answer is either plain JSON or a short Server-Sent Events stream whose
/// "data:" lines carry the same JSON-RPC message. initialize → notifications/initialized starts a session
/// (Mcp-Session-Id header), then tools/list and tools/call. Plain HttpClient on purpose, like Gmail:
/// four methods do not justify a protocol SDK, and every byte on the wire stays visible here.
/// </summary>
public sealed class DjinniMcpClient(
    IHttpClientFactory httpFactory,
    IOptions<DjinniMcpOptions> options,
    DjinniMcpTokenStore tokens,
    ILogger<DjinniMcpClient> logger)
{
    public const string HttpClientName = "djinni-mcp";
    private const string ProtocolVersion = "2025-06-18";

    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private string? _sessionId;
    private string? _negotiatedVersion;
    private bool _initialized;
    private int _nextId;

    public bool IsConfigured => options.Value.IsConfigured;

    /// <summary>Tools seen on the last successful listing (for /status); null before the first one.</summary>
    public IReadOnlyList<McpTool>? LastTools { get; private set; }

    public string? LastError { get; private set; }

    public async Task<IReadOnlyList<McpTool>> ListToolsAsync(CancellationToken ct)
    {
        var tools = new List<McpTool>();
        string? cursor = null;
        do
        {
            var result = await RequestAsync("tools/list", cursor is null ? new JsonObject() : new JsonObject { ["cursor"] = cursor }, ct);
            foreach (var tool in result.GetProperty("tools").EnumerateArray())
            {
                tools.Add(new McpTool(
                    tool.GetProperty("name").GetString()!,
                    tool.TryGetProperty("description", out var d) ? d.GetString() : null,
                    tool.TryGetProperty("inputSchema", out var s) ? s.Clone() : default));
            }

            cursor = result.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null);

        LastTools = tools;
        return tools;
    }

    /// <summary>The tool's result object: "content" (text/JSON blocks), optional "structuredContent", "isError".</summary>
    public Task<JsonElement> CallToolAsync(string name, JsonObject arguments, CancellationToken ct) =>
        RequestAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments }, ct);

    private async Task<JsonElement> RequestAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        try
        {
            await EnsureInitializedAsync(ct);
            try
            {
                return await SendAsync(method, parameters, ct);
            }
            catch (McpSessionExpiredException)
            {
                // The server dropped the session (restart, idle timeout): start a new one and repeat once.
                _initialized = false;
                _sessionId = null;
                await EnsureInitializedAsync(ct);
                return await SendAsync(method, parameters, ct);
            }
        }
        catch (Exception ex) when (ex is DjinniMcpException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LastError = ex.Message;
            throw ex as DjinniMcpException ?? new DjinniMcpException($"Djinni MCP не відповів: {ex.Message}", ex);
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (_initialized)
            return;

        await _sessionGate.WaitAsync(ct);
        try
        {
            if (_initialized)
                return;

            var result = await SendAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "job-hunter-bot", ["version"] = "1.0" }
            }, ct);
            _negotiatedVersion = result.TryGetProperty("protocolVersion", out var v) ? v.GetString() : ProtocolVersion;
            await SendAsync("notifications/initialized", null, ct);
            _initialized = true;
            logger.LogInformation("Djinni MCP session started (protocol {Version})", _negotiatedVersion);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <param name="parameters">Null for a notification: no id, no answer expected (the server replies 202).</param>
    private async Task<JsonElement> SendAsync(string method, JsonObject? parameters, CancellationToken ct)
    {
        var isNotification = parameters is null;
        var id = isNotification ? 0 : Interlocked.Increment(ref _nextId);
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (!isNotification)
        {
            message["id"] = id;
            message["params"] = parameters;
        }

        var http = httpFactory.CreateClient(HttpClientName);
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, options.Value.Url)
            {
                Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAccessTokenAsync(forceRefresh: attempt > 1, ct));
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");
            if (_sessionId is not null)
                request.Headers.Add("Mcp-Session-Id", _sessionId);
            if (_negotiatedVersion is not null)
                request.Headers.Add("MCP-Protocol-Version", _negotiatedVersion);

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 1)
                continue;
            if (response.StatusCode == HttpStatusCode.NotFound && _sessionId is not null && method != "initialize")
                throw new McpSessionExpiredException();
            if (!response.IsSuccessStatusCode)
                throw new DjinniMcpException($"Djinni MCP: HTTP {(int)response.StatusCode} на {method}");

            if (method == "initialize" && response.Headers.TryGetValues("Mcp-Session-Id", out var sessions))
                _sessionId = sessions.FirstOrDefault();
            if (isNotification)
                return default;

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = mediaType == "text/event-stream"
                ? await ReadSseAsync(stream, id, ct)
                : await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return Unwrap(doc.RootElement, method);
        }
    }

    /// <summary>Takes the JSON-RPC answer with our id out of an SSE stream; progress notifications in between are skipped.</summary>
    public static async Task<JsonDocument> ReadSseAsync(Stream stream, int id, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                data.Append(line.AsSpan(5).TrimStart()).Append('\n');
                continue;
            }

            if (line.Length > 0 || data.Length == 0)
                continue;

            // A blank line ends an event.
            var doc = JsonDocument.Parse(data.ToString());
            data.Clear();
            if (doc.RootElement.TryGetProperty("id", out var eventId) && eventId.ValueKind == JsonValueKind.Number && eventId.GetInt32() == id)
                return doc;
            doc.Dispose();
        }

        if (data.Length > 0)
        {
            var last = JsonDocument.Parse(data.ToString());
            if (last.RootElement.TryGetProperty("id", out var lastId) && lastId.ValueKind == JsonValueKind.Number && lastId.GetInt32() == id)
                return last;
            last.Dispose();
        }

        throw new DjinniMcpException("Djinni MCP закрив потік без відповіді");
    }

    private static JsonElement Unwrap(JsonElement message, string method)
    {
        if (message.TryGetProperty("error", out var error))
        {
            var text = error.TryGetProperty("message", out var m) ? m.GetString() : error.GetRawText();
            throw new DjinniMcpException($"Djinni MCP ({method}): {text}");
        }

        return message.GetProperty("result").Clone();
    }

    private sealed class McpSessionExpiredException() : Exception("MCP session expired");
}
