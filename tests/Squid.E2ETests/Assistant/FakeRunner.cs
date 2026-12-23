using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using Squid.Api.Mcp;

namespace Squid.E2ETests.Assistant;

/// <summary>One answer of the server to the fake runner: the status, the whole envelope, and its data.</summary>
public sealed record RunnerReply(HttpStatusCode Status, JsonNode Body, string Raw)
{
    public JsonNode Data => Body?["data"];

    public string ErrorKind => Body?["errorKind"]?.GetValue<string>();
}

/// <summary>
/// A small runner in C# that speaks the contract (<c>PROTOCOL.md</c>) over real HTTP to the API host, exactly as the TypeScript runner does: it pairs with a code, reports what it is, takes work by long poll, streams text, heartbeats and finishes; and, as its
/// harness's stdio proxy does, it calls <c>/mcp</c> with the run token (the official MCP client, so the whole transport is real). It keeps every request and answer it sees, with the credentials replaced by placeholders, for the examples the runner's own
/// contract tests read. It is only ever a client: it has no way to do anything a real runner cannot.
/// </summary>
public sealed class FakeRunner(HttpClient http, Uri baseAddress, ExampleRecorder examples = null)
{
    public const string RunnerPath = "/api/v2/assistant-runners";

    public string Token { get; set; }

    public Guid Id { get; private set; }

    public async Task<RunnerReply> PairAsync(string code, string name = "Mars's MacBook", string platform = "darwin-arm64", string version = "0.1.0", string example = "pair")
    {
        var reply = await SendAsync(HttpMethod.Post, RunnerPath, new { code, name, platform, version }, token: null, example);

        if (reply.Status == HttpStatusCode.OK)
        {
            Id = Guid.Parse(reply.Data!["id"]!.GetValue<string>());
            Token = reply.Data["token"]!.GetValue<string>();
        }

        return reply;
    }

    public Task<RunnerReply> PresenceAsync(object[] harnesses = null, string name = "Mars's MacBook", string example = "presence") => SendAsync(HttpMethod.Put, $"{RunnerPath}/me", new { name, platform = "darwin-arm64", version = "0.1.0", harnesses = harnesses ?? [Antigravity()] }, Token, example);

    public static object Antigravity(bool ready = true) => new { id = "antigravity", displayName = "Antigravity", version = "1.5.31", ready, problem = ready ? null : "not signed in" };

    public Task<RunnerReply> WorkAsync(int wait = 0, string example = null) => SendAsync(HttpMethod.Get, $"{RunnerPath}/me/work?wait={wait}", null, Token, example);

    public Task<RunnerReply> TextAsync(Guid runId, int attempt, int seq, string text, string example = null) => SendAsync(HttpMethod.Post, $"{RunnerPath}/me/runs/{runId}/text", new { attempt, seq, text }, Token, example);

    public Task<RunnerReply> HeartbeatAsync(Guid runId, int attempt, string example = null) => SendAsync(HttpMethod.Post, $"{RunnerPath}/me/runs/{runId}/heartbeat", new { attempt }, Token, example);

    public Task<RunnerReply> FinishAsync(Guid runId, int attempt, string outcome = "completed", object error = null, object usage = null, string example = null) => SendAsync(HttpMethod.Post, $"{RunnerPath}/me/runs/{runId}/finish", new { attempt, outcome, error, usage = usage ?? new { inputTokens = 120, outputTokens = 45 }, harnessVersion = "1.5.31", model = "gemini-4-neon-high" }, Token, example);

    /// <summary>Polls for work until a run comes (or the time is up), as the real runner does between its long polls.</summary>
    public async Task<JsonNode> NextRunAsync(int seconds = 30, string example = null)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);

        while (DateTime.UtcNow < until)
        {
            var reply = await WorkAsync(wait: 2, example);

            if (reply.Status != HttpStatusCode.OK) throw new InvalidOperationException($"work answered {(int)reply.Status}: {reply.Raw}");

            if (reply.Data!["run"] is { } run) return run;
        }

        throw new TimeoutException("No run was handed to the runner. Check assistant_run and assistant_conversation.runner_id of the test database.");
    }

    /// <summary>The harness's view of Squid: the official MCP client over Streamable HTTP, carrying only the run token.</summary>
    public async Task<McpClient> ConnectMcpAsync(string runToken, string mcpUrl = null, bool relaysProgress = false)
    {
        var headers = new Dictionary<string, string> { ["X-Squid-Run-Token"] = runToken };

        if (relaysProgress) headers["X-Squid-Relays-Progress"] = "1";

        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(mcpUrl ?? new Uri(baseAddress, McpEndpoint.Path).ToString()), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = headers });

        return await McpClient.CreateAsync(transport);
    }

    /// <summary>One raw JSON-RPC request of the harness's proxy to <c>/mcp</c> (the SDK's Streamable HTTP answers JSON or one server-sent message), with the run token as its only credential.</summary>
    public async Task<RunnerReply> McpRawAsync(string runToken, string method, object parameters = null, string example = null, string credentialHeader = "X-Squid-Run-Token")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, McpEndpoint.Path) { Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }, ExampleRecorder.Json), Encoding.UTF8, "application/json") };

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        if (runToken != null) request.Headers.TryAddWithoutValidation(credentialHeader, runToken);

        using var response = await http.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        var json = raw.Split('\n').Where(l => l.StartsWith("data:")).Select(l => l[5..].Trim()).FirstOrDefault() ?? raw;
        var reply = new RunnerReply(response.StatusCode, string.IsNullOrWhiteSpace(json) ? null : TryParse(json), raw);

        examples?.Record(example, HttpMethod.Post, McpEndpoint.Path, credentialHeader, runToken != null, new { jsonrpc = "2.0", id = 1, method, @params = parameters }, reply);

        return reply;
    }

    public async Task<RunnerReply> SendAsync(HttpMethod method, string path, object body, string token, string example = null, string headerName = "X-Squid-Runner-Token")
    {
        using var request = new HttpRequestMessage(method, path);

        if (token != null) request.Headers.TryAddWithoutValidation(headerName, token);

        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body, ExampleRecorder.Json), Encoding.UTF8, "application/json");

        using var response = await http.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        var reply = new RunnerReply(response.StatusCode, string.IsNullOrWhiteSpace(raw) ? null : TryParse(raw), raw);

        examples?.Record(example, method, path, headerName, token != null, body, reply);

        return reply;
    }

    private static JsonNode TryParse(string raw)
    {
        try
        {
            return JsonNode.Parse(raw);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Keeps the bodies of what the fake runner sent and received, a file per case, with every credential replaced by a placeholder. Writes nothing unless it was given a folder.</summary>
public sealed class ExampleRecorder(string directory)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never };

    private static readonly Dictionary<string, string> Placeholders = new(StringComparer.OrdinalIgnoreCase) { ["code"] = "<pairing-code>", ["token"] = "<runner-token>", ["runToken"] = "<run-token>", ["mcpUrl"] = "https://squid.example.com/mcp" };

    public void Record(string name, HttpMethod method, string path, string header, bool sentCredential, object body, RunnerReply reply)
    {
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(name)) return;

        var example = new JsonObject
        {
            ["request"] = new JsonObject { ["method"] = method.Method, ["path"] = path, ["headers"] = sentCredential ? new JsonObject { [header] = header == "X-Squid-Run-Token" ? "<run-token>" : "<runner-token>" } : new JsonObject(), ["body"] = body == null ? null : Redact(JsonSerializer.SerializeToNode(body, Json)) },
            ["response"] = new JsonObject { ["status"] = (int)reply.Status, ["body"] = Redact(reply.Body?.DeepClone()) }
        };

        Directory.CreateDirectory(directory);
        File.WriteAllText(System.IO.Path.Combine(directory, $"{name}.json"), example.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
    }

    // Changes the tree in place: the value of a credential becomes its placeholder (a pairing code, the runner token a pairing answers with, a run token); everything else is left as the server wrote it, a plan's own token included.
    private static JsonNode Redact(JsonNode node, string parent = null)
    {
        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(p => p.Key).ToList())
            {
                if (obj[key] is JsonValue value && value.TryGetValue<string>(out _) && IsCredential(key, parent)) obj[key] = Placeholders[key];
                else Redact(obj[key], key);
            }
        }

        if (node is JsonArray array)
        {
            foreach (var item in array) Redact(item, parent);
        }

        return node;
    }

    private static bool IsCredential(string key, string parent) => Placeholders.ContainsKey(key) && (key != "token" || parent is null or "data");
}
