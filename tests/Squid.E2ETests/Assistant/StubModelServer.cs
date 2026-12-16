using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace Squid.E2ETests.Assistant;

public enum StubAnswer
{
    CallsTool,
    TextOnly
}

/// <summary>One tool call a scripted turn asks for.</summary>
public sealed record StubToolCall(string Id, string Name, string ArgumentsJson);

/// <summary>
/// One turn of a scripted conversation: the text deltas, the tool calls (none: the turn ends the answer), and what to do after the text and before the
/// turn finishes (<see cref="Hold"/>: wait, e.g. for a test to cancel the run or to expire its lease; it is given the request's abort token).
/// </summary>
public sealed record StubTurn(IReadOnlyList<string> TextDeltas, IReadOnlyList<StubToolCall> ToolCalls = null, Func<CancellationToken, Task> Hold = null)
{
    /// <summary>Reset the connection after the text and the hold, instead of finishing the turn: a peer that vanished mid-answer.</summary>
    public bool Abort { get; init; }

    /// <summary>Finish as an answer the output limit cut off (<c>length</c> / <c>max_tokens</c>) instead of a complete one.</summary>
    public bool CutOff { get; init; }

    /// <summary>Answer with this HTTP status and no stream at all (a 503, a 429), with <see cref="Headers"/>.</summary>
    public int? Status { get; init; }

    public IReadOnlyDictionary<string, string> Headers { get; init; }

    public static StubTurn Fail(int status, params (string Name, string Value)[] headers) => new([]) { Status = status, Headers = headers.ToDictionary(h => h.Name, h => h.Value) };

    public static StubTurn Say(params string[] deltas) => new(deltas);

    public static StubTurn Call(string text, params StubToolCall[] calls) => new(text == null ? [] : [text], calls);
}

/// <summary>
/// A real Kestrel server on a loopback port that speaks both model wire formats as server-sent events: OpenAI Chat Completions
/// (<c>/v1/chat/completions</c>) and Anthropic Messages (<c>/v1/messages</c>). It accepts one API key; any other key is answered 401 with a body that
/// carries <see cref="BodyCanary"/> and the key it received, so a test can prove neither reaches the API's answer.
/// </summary>
public sealed class StubModelServer : IAsyncDisposable
{
    public const string Key = "test-key-not-real";
    public const string BodyCanary = "stub-body-canary-4f2a";

    private readonly WebApplication _app;

    private StubModelServer(WebApplication app, int port)
    {
        _app = app;
        Port = port;
    }

    public int Port { get; }

    public string Root => $"http://127.0.0.1:{Port}";

    public StubAnswer Answer { get; set; } = StubAnswer.CallsTool;

    public List<JsonNode> Bodies { get; } = new();

    /// <summary>When set, answers every request with the turn it returns (request number from 1, and the request body) instead of the connection-test answers.</summary>
    public Func<int, JsonNode, StubTurn> Script { get; set; }

    /// <summary>When set, every request is answered with a 307 to this address (and nothing else), as a gateway that moved would.</summary>
    public string RedirectTo { get; set; }

    /// <summary>When true every request is refused as a wrong key would be.</summary>
    public bool RejectKey { get; set; }

    /// <summary>How many requests were cut off by the caller while the stub still held them.</summary>
    public int Aborted => _aborted;

    private int _aborted;

    public static async Task<StubModelServer> StartAsync()
    {
        var port = FreePort();
        var builder = WebApplication.CreateSlimBuilder();

        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Logging.ClearProviders();

        var app = builder.Build();
        var stub = new StubModelServer(app, port);

        app.MapPost("/v1/chat/completions", stub.OpenAiAsync);
        app.MapPost("/v1/messages", stub.AnthropicAsync);

        await app.StartAsync().ConfigureAwait(false);

        return stub;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);

        listener.Start();

        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        listener.Stop();

        return port;
    }

    private async Task OpenAiAsync(HttpContext context)
    {
        var received = context.Request.Headers.Authorization.ToString().Replace("Bearer ", string.Empty);

        if (!await AcceptAsync(context, received).ConfigureAwait(false)) return;

        var turn = ScriptedTurn(context);

        if (await RefuseAsync(context, turn).ConfigureAwait(false)) return;

        await StartStreamAsync(context).ConfigureAwait(false);

        if (turn != null) await ScriptedOpenAiAsync(context, turn).ConfigureAwait(false);
        else foreach (var data in Answer == StubAnswer.CallsTool ? OpenAiToolCall() : OpenAiText()) await WriteAsync(context, null, data).ConfigureAwait(false);

        await WriteAsync(context, null, "[DONE]").ConfigureAwait(false);
    }

    private async Task AnthropicAsync(HttpContext context)
    {
        var version = context.Request.Headers["anthropic-version"].ToString();

        if (version != "2023-06-01") { context.Response.StatusCode = 400; return; }

        if (!await AcceptAsync(context, context.Request.Headers["x-api-key"].ToString()).ConfigureAwait(false)) return;

        var turn = ScriptedTurn(context);

        if (await RefuseAsync(context, turn).ConfigureAwait(false)) return;

        await StartStreamAsync(context).ConfigureAwait(false);

        if (turn != null) await ScriptedAnthropicAsync(context, turn).ConfigureAwait(false);
        else foreach (var (name, data) in Answer == StubAnswer.CallsTool ? AnthropicToolCall() : AnthropicText()) await WriteAsync(context, name, data).ConfigureAwait(false);
    }

    private async Task<bool> AcceptAsync(HttpContext context, string receivedKey)
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);

        var body = JsonNode.Parse(await reader.ReadToEndAsync().ConfigureAwait(false));

        lock (Bodies)
        {
            Bodies.Add(body);
            context.Items["stub.number"] = Bodies.Count;
            context.Items["stub.body"] = body;
        }

        if (RedirectTo != null)
        {
            context.Response.StatusCode = 307;
            context.Response.Headers.Location = RedirectTo;

            return false;
        }

        if (receivedKey == Key && !RejectKey) return true;

        context.Response.StatusCode = 401;
        context.Response.ContentType = "application/json";

        await context.Response.WriteAsync($"{{\"error\":{{\"message\":\"{BodyCanary} bad key {receivedKey}\"}}}}").ConfigureAwait(false);

        return false;
    }

    // A scripted turn that is a failed status: the answer is that status (and its headers) and nothing else.
    private static Task<bool> RefuseAsync(HttpContext context, StubTurn turn)
    {
        if (turn?.Status is not { } status) return Task.FromResult(false);

        context.Response.StatusCode = status;

        foreach (var (name, value) in turn.Headers ?? new Dictionary<string, string>()) context.Response.Headers[name] = value;

        return Task.FromResult(true);
    }

    private static Task StartStreamAsync(HttpContext context)
    {
        context.Response.ContentType = "text/event-stream";

        return context.Response.Body.FlushAsync();
    }

    private static async Task WriteAsync(HttpContext context, string name, string data)
    {
        await context.Response.WriteAsync((name == null ? string.Empty : $"event: {name}\n") + $"data: {data}\n\n").ConfigureAwait(false);
        await context.Response.Body.FlushAsync().ConfigureAwait(false);
    }

    // The number and body of the request being answered are kept on the request by AcceptAsync, so concurrent requests never see each other's.
    private StubTurn ScriptedTurn(HttpContext context) => Script?.Invoke((int)context.Items["stub.number"], (JsonNode)context.Items["stub.body"]);

    private async Task HoldAsync(HttpContext context, StubTurn turn)
    {
        if (turn.Hold == null) return;

        try
        {
            await turn.Hold(context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _aborted);

            throw;
        }
    }

    private static string Json(string text) => System.Text.Json.JsonSerializer.Serialize(text);

    private async Task ScriptedOpenAiAsync(HttpContext context, StubTurn turn)
    {
        foreach (var text in turn.TextDeltas) await WriteAsync(context, null, $"{{\"choices\":[{{\"index\":0,\"delta\":{{\"role\":\"assistant\",\"content\":{Json(text)}}},\"finish_reason\":null}}]}}").ConfigureAwait(false);

        await HoldAsync(context, turn).ConfigureAwait(false);

        if (turn.Abort)
        {
            context.Abort();

            return;
        }

        var calls = turn.ToolCalls ?? [];

        for (var i = 0; i < calls.Count; i++)
        {
            await WriteAsync(context, null, $"{{\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":[{{\"index\":{i},\"id\":\"{calls[i].Id}\",\"type\":\"function\",\"function\":{{\"name\":\"{calls[i].Name}\",\"arguments\":\"\"}}}}]}},\"finish_reason\":null}}]}}").ConfigureAwait(false);
            await WriteAsync(context, null, $"{{\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":[{{\"index\":{i},\"function\":{{\"arguments\":{Json(calls[i].ArgumentsJson)}}}}}]}},\"finish_reason\":null}}]}}").ConfigureAwait(false);
        }

        await WriteAsync(context, null, $"{{\"choices\":[{{\"index\":0,\"delta\":{{}},\"finish_reason\":\"{(turn.CutOff ? "length" : calls.Count > 0 ? "tool_calls" : "stop")}\"}}]}}").ConfigureAwait(false);
        await WriteAsync(context, null, "{\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5}}").ConfigureAwait(false);
    }

    private async Task ScriptedAnthropicAsync(HttpContext context, StubTurn turn)
    {
        await WriteAsync(context, "message_start", "{\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":10,\"output_tokens\":1}}}").ConfigureAwait(false);

        var index = 0;

        if (turn.TextDeltas.Count > 0)
        {
            await WriteAsync(context, "content_block_start", "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}").ConfigureAwait(false);

            foreach (var text in turn.TextDeltas) await WriteAsync(context, "content_block_delta", $"{{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"text_delta\",\"text\":{Json(text)}}}}}").ConfigureAwait(false);

            await WriteAsync(context, "content_block_stop", "{\"type\":\"content_block_stop\",\"index\":0}").ConfigureAwait(false);

            index = 1;
        }

        await HoldAsync(context, turn).ConfigureAwait(false);

        if (turn.Abort)
        {
            context.Abort();

            return;
        }

        var calls = turn.ToolCalls ?? [];

        foreach (var call in calls)
        {
            await WriteAsync(context, "content_block_start", $"{{\"type\":\"content_block_start\",\"index\":{index},\"content_block\":{{\"type\":\"tool_use\",\"id\":\"{call.Id}\",\"name\":\"{call.Name}\",\"input\":{{}}}}}}").ConfigureAwait(false);
            await WriteAsync(context, "content_block_delta", $"{{\"type\":\"content_block_delta\",\"index\":{index},\"delta\":{{\"type\":\"input_json_delta\",\"partial_json\":{Json(call.ArgumentsJson)}}}}}").ConfigureAwait(false);
            await WriteAsync(context, "content_block_stop", $"{{\"type\":\"content_block_stop\",\"index\":{index}}}").ConfigureAwait(false);

            index++;
        }

        await WriteAsync(context, "message_delta", $"{{\"type\":\"message_delta\",\"delta\":{{\"stop_reason\":\"{(turn.CutOff ? "max_tokens" : calls.Count > 0 ? "tool_use" : "end_turn")}\"}},\"usage\":{{\"output_tokens\":5}}}}").ConfigureAwait(false);
        await WriteAsync(context, "message_stop", "{\"type\":\"message_stop\"}").ConfigureAwait(false);
    }

    private static string[] OpenAiToolCall() =>
    [
        """{"choices":[{"index":0,"delta":{"role":"assistant","content":null,"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"echo","arguments":""}}]},"finish_reason":null}]}""",
        """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"text\":"}}]},"finish_reason":null}]}""",
        """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"ping\"}"}}]},"finish_reason":null}]}""",
        """{"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}""",
        """{"choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5}}"""
    ];

    private static string[] OpenAiText() =>
    [
        """{"choices":[{"index":0,"delta":{"role":"assistant","content":"I would rather just talk."},"finish_reason":null}]}""",
        """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
        """{"choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5}}"""
    ];

    private static (string, string)[] AnthropicToolCall() =>
    [
        ("message_start", """{"type":"message_start","message":{"usage":{"input_tokens":10,"output_tokens":1}}}"""),
        ("content_block_start", """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_1","name":"echo","input":{}}}"""),
        ("content_block_delta", """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"text\":"}}"""),
        ("content_block_delta", """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"\"ping\"}"}}"""),
        ("content_block_stop", """{"type":"content_block_stop","index":0}"""),
        ("message_delta", """{"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":5}}"""),
        ("message_stop", """{"type":"message_stop"}""")
    ];

    private static (string, string)[] AnthropicText() =>
    [
        ("message_start", """{"type":"message_start","message":{"usage":{"input_tokens":10,"output_tokens":1}}}"""),
        ("content_block_start", """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""),
        ("content_block_delta", """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"I would rather just talk."}}"""),
        ("content_block_stop", """{"type":"content_block_stop","index":0}"""),
        ("message_delta", """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":5}}"""),
        ("message_stop", """{"type":"message_stop"}""")
    ];
}
