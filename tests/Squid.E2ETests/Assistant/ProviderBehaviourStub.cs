using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Squid.E2ETests.Assistant;

/// <summary>
/// A real Kestrel server on a loopback port that behaves like a model that thinks, in both wire formats, and refuses what the real providers refuse: the Anthropic endpoint (<c>/v1/messages</c>) answers 400 when an assistant
/// message of the tool-use turn in progress does not start with the thinking block (and signature) it produced; the DeepSeek-style endpoint (<c>/v1/chat/completions</c>) answers 400 when an assistant message with tool calls lacks
/// <c>reasoning_content</c>. Shapes follow https://platform.claude.com/docs/en/build-with-claude/streaming , https://platform.claude.com/docs/en/build-with-claude/thinking and https://api-docs.deepseek.com/guides/thinking_mode .
/// Every request body is kept; the first request may be held back (<see cref="FirstRequestDelay"/>) like a gateway that queues.
/// </summary>
public sealed class ProviderBehaviourStub : IAsyncDisposable
{
    public const string Key = StubModelServer.Key;
    public const string Signature = "sig-e2e-9f3a";
    public const string ThinkingCanary = "thinking-canary-5d81";
    public const string ReasoningCanary = "reasoning-canary-3b72";

    private readonly WebApplication _app;

    private int _requests;
    private int _aborted;

    private ProviderBehaviourStub(WebApplication app, int port)
    {
        _app = app;
        Port = port;
    }

    public int Port { get; }

    public string Root => $"http://127.0.0.1:{Port}";

    public List<JsonNode> Bodies { get; } = new();

    public List<int> Statuses { get; } = new();

    public TimeSpan FirstRequestDelay { get; set; }

    /// <summary>When set, the arguments every tool call is made with, instead of valid ones: text a model wrote that is not a JSON object.</summary>
    public string ArgumentsOverride { get; set; }

    /// <summary>When set, the first answer of a turn is cut off by the output limit after its thinking and a few words of text; the request that continues it (its last message asks the model to go on) is then answered as any other.</summary>
    public bool CutOffFirst { get; set; }

    public int Aborted => _aborted;

    public static async Task<ProviderBehaviourStub> StartAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);

        listener.Start();

        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        listener.Stop();

        var builder = WebApplication.CreateSlimBuilder();

        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Logging.ClearProviders();

        var app = builder.Build();
        var stub = new ProviderBehaviourStub(app, port);

        app.MapPost("/v1/messages", stub.AnthropicAsync);
        app.MapPost("/v1/chat/completions", stub.OpenAiAsync);

        await app.StartAsync().ConfigureAwait(false);

        return stub;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<JsonNode> ReadAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);

        var body = JsonNode.Parse(await reader.ReadToEndAsync().ConfigureAwait(false));
        var number = Interlocked.Increment(ref _requests);

        lock (Bodies) Bodies.Add(body);

        if (number == 1 && FirstRequestDelay > TimeSpan.Zero) await HoldAsync(context).ConfigureAwait(false);

        return body;
    }

    private async Task HoldAsync(HttpContext context)
    {
        try
        {
            await Task.Delay(FirstRequestDelay, context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _aborted);

            throw;
        }
    }

    private async Task RefuseAsync(HttpContext context, int status, string json)
    {
        lock (Statuses) Statuses.Add(status);

        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";

        await context.Response.WriteAsync(json).ConfigureAwait(false);
    }

    private static async Task WriteAsync(HttpContext context, string name, string data)
    {
        await context.Response.WriteAsync((name == null ? string.Empty : $"event: {name}\n") + $"data: {data}\n\n").ConfigureAwait(false);
        await context.Response.Body.FlushAsync().ConfigureAwait(false);
    }

    private async Task BeginStreamAsync(HttpContext context)
    {
        lock (Statuses) Statuses.Add(200);

        context.Response.ContentType = "text/event-stream";

        await context.Response.Body.FlushAsync().ConfigureAwait(false);
    }

    private static string ToolToCall(JsonNode body)
    {
        var names = body["tools"]!.AsArray().Select(t => (t!["name"] ?? t["function"]!["name"])!.GetValue<string>()).ToList();

        return names.Contains("squid_get_context") ? "squid_get_context" : names[0];
    }

    private string ArgumentsFor(string tool) => ArgumentsOverride ?? (tool == "echo" ? "{\"text\":\"ping\"}" : "{}");

    // ── Anthropic ───────────────────────────────────────────────────────────

    private async Task AnthropicAsync(HttpContext context)
    {
        if (context.Request.Headers["x-api-key"].ToString() != Key) { await RefuseAsync(context, 401, "{}").ConfigureAwait(false); return; }

        var body = await ReadAsync(context).ConfigureAwait(false);

        if ((AnthropicRefusal(body) ?? ContinuationRefusal(body)) is { } refusal)
        {
            await RefuseAsync(context, 400, $"{{\"type\":\"error\",\"error\":{{\"type\":\"invalid_request_error\",\"message\":\"{refusal}\"}}}}").ConfigureAwait(false);

            return;
        }

        await BeginStreamAsync(context).ConfigureAwait(false);

        var tool = ToolToCall(body);
        var answered = AnthropicTurnHasToolResult(body);

        await WriteAsync(context, "message_start", "{\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":5,\"cache_creation_input_tokens\":100,\"cache_read_input_tokens\":200,\"output_tokens\":1}}}").ConfigureAwait(false);

        if (CutOffFirst && !answered && !IsContinuation(body)) await AnthropicCutOffAsync(context).ConfigureAwait(false);
        else if (answered) await AnthropicTextAsync(context).ConfigureAwait(false);
        else await AnthropicThinkingAndToolAsync(context, tool).ConfigureAwait(false);

        await WriteAsync(context, "message_stop", "{\"type\":\"message_stop\"}").ConfigureAwait(false);
    }

    private static async Task AnthropicTextAsync(HttpContext context)
    {
        await WriteAsync(context, "content_block_start", "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}").ConfigureAwait(false);
        await WriteAsync(context, "content_block_delta", "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"All done.\"}}").ConfigureAwait(false);
        await WriteAsync(context, "content_block_stop", "{\"type\":\"content_block_stop\",\"index\":0}").ConfigureAwait(false);
        await WriteAsync(context, "message_delta", "{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":4}}").ConfigureAwait(false);
    }

    private static async Task AnthropicCutOffAsync(HttpContext context)
    {
        await WriteAsync(context, "content_block_start", "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"\"}}").ConfigureAwait(false);
        await WriteAsync(context, "content_block_delta", $"{{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"thinking_delta\",\"thinking\":\"{ThinkingCanary}\"}}}}").ConfigureAwait(false);
        await WriteAsync(context, "content_block_delta", $"{{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"signature_delta\",\"signature\":\"{Signature}\"}}}}").ConfigureAwait(false);
        await WriteAsync(context, "content_block_stop", "{\"type\":\"content_block_stop\",\"index\":0}").ConfigureAwait(false);
        await WriteAsync(context, "content_block_start", "{\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}").ConfigureAwait(false);
        await WriteAsync(context, "content_block_delta", "{\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"text_delta\",\"text\":\"Half an \"}}").ConfigureAwait(false);
        await WriteAsync(context, "message_delta", "{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"max_tokens\"},\"usage\":{\"output_tokens\":30}}").ConfigureAwait(false);
    }

    private async Task AnthropicThinkingAndToolAsync(HttpContext context, string tool)
    {
        await WriteAsync(context, "content_block_start", "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"\"}}").ConfigureAwait(false);
        await WriteAsync(context, "content_block_delta", $"{{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"thinking_delta\",\"thinking\":\"{ThinkingCanary}\"}}}}").ConfigureAwait(false);
        await WriteAsync(context, "content_block_delta", $"{{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"signature_delta\",\"signature\":\"{Signature}\"}}}}").ConfigureAwait(false);
        await WriteAsync(context, "content_block_stop", "{\"type\":\"content_block_stop\",\"index\":0}").ConfigureAwait(false);
        await WriteAsync(context, "content_block_start", $"{{\"type\":\"content_block_start\",\"index\":1,\"content_block\":{{\"type\":\"tool_use\",\"id\":\"toolu_e2e\",\"name\":\"{tool}\",\"input\":{{}}}}}}").ConfigureAwait(false);
        await WriteAsync(context, "content_block_delta", $"{{\"type\":\"content_block_delta\",\"index\":1,\"delta\":{{\"type\":\"input_json_delta\",\"partial_json\":{JsonSerializer.Serialize(ArgumentsFor(tool))}}}}}").ConfigureAwait(false);
        await WriteAsync(context, "content_block_stop", "{\"type\":\"content_block_stop\",\"index\":1}").ConfigureAwait(false);
        await WriteAsync(context, "message_delta", "{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"},\"usage\":{\"output_tokens\":30}}").ConfigureAwait(false);
    }

    private static bool IsUserText(JsonNode message) => message["role"]!.GetValue<string>() == "user" && (message["content"] is JsonValue || message["content"]!.AsArray().Any(b => b!["type"]!.GetValue<string>() == "text"));

    private static List<JsonNode> TurnInProgress(JsonNode body)
    {
        var messages = body["messages"]!.AsArray().ToList();
        var start = messages.FindLastIndex(m => IsUserText(m!));

        return messages.Skip(start + 1).ToList()!;
    }

    private static bool AnthropicTurnHasToolResult(JsonNode body) => TurnInProgress(body).Any(m => m!["role"]!.GetValue<string>() == "user");

    // The refusal of the real API: a tool-use turn whose assistant message does not start with the thinking block it produced, unmodified.
    private static string AnthropicRefusal(JsonNode body)
    {
        foreach (var message in TurnInProgress(body).Where(m => m!["role"]!.GetValue<string>() == "assistant"))
        {
            var blocks = message!["content"]!.AsArray();

            if (blocks.Any(b => b!["type"]!.GetValue<string>() == "tool_use") && !(blocks[0]!["type"]!.GetValue<string>() == "thinking" && blocks[0]!["signature"]!.GetValue<string>() == Signature))
                return "Expected `thinking` or `redacted_thinking`, but found `tool_use`. When `thinking` is enabled, a final `assistant` message must start with a thinking block.";
        }

        return null;
    }

    // The request that continues a cut-off answer: its last message is the server's ask to go on.
    private static bool IsContinuation(JsonNode body) => body["messages"]!.AsArray().LastOrDefault() is { } last && last["role"]!.GetValue<string>() == "user" && last.ToJsonString().Contains("cut off by the output length limit");

    // What the real APIs refuse on a continuation: a thinking block of any message that is not the signature it was given (Anthropic), and an assistant message that comes back without the reasoning it produced (DeepSeek).
    private static string ContinuationRefusal(JsonNode body)
    {
        foreach (var message in body["messages"]!.AsArray().Where(m => m!["role"]!.GetValue<string>() == "assistant" && m["content"] is JsonArray))
            if (message!["content"]!.AsArray().Any(b => b!["type"]!.GetValue<string>() == "thinking" && b["signature"]!.GetValue<string>() != Signature))
                return "Invalid `signature` in `thinking` block.";

        return null;
    }

    // ── DeepSeek-style Chat Completions ─────────────────────────────────────

    // A thinking model's assistant message that precedes the request to go on must have its reasoning (the stub is one that insists, as DeepSeek does for the turn in progress).
    private static bool ContinuedWithoutReasoning(JsonNode body)
    {
        var messages = body["messages"]!.AsArray();
        var before = messages.Count >= 2 ? messages[^2] : null;

        return before is not null && before["role"]!.GetValue<string>() == "assistant" && string.IsNullOrEmpty(before["reasoning_content"]?.GetValue<string>());
    }

    private async Task OpenAiAsync(HttpContext context)
    {
        if (context.Request.Headers.Authorization.ToString() != $"Bearer {Key}") { await RefuseAsync(context, 401, "{}").ConfigureAwait(false); return; }

        var body = await ReadAsync(context).ConfigureAwait(false);

        if (body["messages"]!.AsArray().Any(m => m!["role"]!.GetValue<string>() == "assistant" && m["tool_calls"] is JsonArray { Count: > 0 } && string.IsNullOrEmpty(m["reasoning_content"]?.GetValue<string>())))
        {
            await RefuseAsync(context, 400, "{\"error\":{\"message\":\"Missing `reasoning_content` field in the assistant message\",\"type\":\"invalid_request_error\"}}").ConfigureAwait(false);

            return;
        }

        if (IsContinuation(body) && ContinuedWithoutReasoning(body))
        {
            await RefuseAsync(context, 400, "{\"error\":{\"message\":\"Missing `reasoning_content` field in the assistant message\",\"type\":\"invalid_request_error\"}}").ConfigureAwait(false);

            return;
        }

        await BeginStreamAsync(context).ConfigureAwait(false);

        var tool = ToolToCall(body);
        var messages = body["messages"]!.AsArray();
        var answered = messages.Last()!["role"]!.GetValue<string>() == "tool";

        if (CutOffFirst && !answered && !IsContinuation(body))
        {
            await WriteAsync(context, null, $"{{\"choices\":[{{\"index\":0,\"delta\":{{\"role\":\"assistant\",\"content\":null,\"reasoning_content\":\"{ReasoningCanary}\"}},\"finish_reason\":null}}]}}").ConfigureAwait(false);
            await WriteAsync(context, null, "{\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Half an \"},\"finish_reason\":null}]}").ConfigureAwait(false);
            await WriteAsync(context, null, "{\"choices\":[{\"index\":0,\"delta\":{\"content\":\"\"},\"finish_reason\":\"length\"}]}").ConfigureAwait(false);
        }
        else if (answered)
        {
            await WriteAsync(context, null, "{\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"All done.\"},\"finish_reason\":null}]}").ConfigureAwait(false);
            await WriteAsync(context, null, "{\"choices\":[{\"index\":0,\"delta\":{\"content\":\"\"},\"finish_reason\":\"stop\"}]}").ConfigureAwait(false);
        }
        else
        {
            await WriteAsync(context, null, $"{{\"choices\":[{{\"index\":0,\"delta\":{{\"role\":\"assistant\",\"content\":null,\"reasoning_content\":\"{ReasoningCanary}\"}},\"finish_reason\":null}}]}}").ConfigureAwait(false);
            await WriteAsync(context, null, $"{{\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":[{{\"index\":0,\"id\":\"call_e2e\",\"type\":\"function\",\"function\":{{\"name\":\"{tool}\",\"arguments\":{JsonSerializer.Serialize(ArgumentsFor(tool))}}}}}]}},\"finish_reason\":null}}]}}").ConfigureAwait(false);
            await WriteAsync(context, null, "{\"choices\":[{\"index\":0,\"delta\":{\"content\":\"\"},\"finish_reason\":\"tool_calls\"}]}").ConfigureAwait(false);
        }

        await WriteAsync(context, null, "{\"choices\":[],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":20,\"prompt_cache_hit_tokens\":80,\"prompt_cache_miss_tokens\":20}}").ConfigureAwait(false);
        await WriteAsync(context, null, "[DONE]").ConfigureAwait(false);
    }
}
