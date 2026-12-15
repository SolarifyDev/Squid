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

        await StartStreamAsync(context).ConfigureAwait(false);

        foreach (var data in Answer == StubAnswer.CallsTool ? OpenAiToolCall() : OpenAiText()) await WriteAsync(context, null, data).ConfigureAwait(false);

        await WriteAsync(context, null, "[DONE]").ConfigureAwait(false);
    }

    private async Task AnthropicAsync(HttpContext context)
    {
        var version = context.Request.Headers["anthropic-version"].ToString();

        if (version != "2023-06-01") { context.Response.StatusCode = 400; return; }

        if (!await AcceptAsync(context, context.Request.Headers["x-api-key"].ToString()).ConfigureAwait(false)) return;

        await StartStreamAsync(context).ConfigureAwait(false);

        foreach (var (name, data) in Answer == StubAnswer.CallsTool ? AnthropicToolCall() : AnthropicText()) await WriteAsync(context, name, data).ConfigureAwait(false);
    }

    private async Task<bool> AcceptAsync(HttpContext context, string receivedKey)
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);

        Bodies.Add(JsonNode.Parse(await reader.ReadToEndAsync().ConfigureAwait(false)));

        if (receivedKey == Key) return true;

        context.Response.StatusCode = 401;
        context.Response.ContentType = "application/json";

        await context.Response.WriteAsync($"{{\"error\":{{\"message\":\"{BodyCanary} bad key {receivedKey}\"}}}}").ConfigureAwait(false);

        return false;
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
