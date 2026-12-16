using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

/// <summary>
/// Three checks: (1) the endpoint answers and accepts the key, (2) the model answers a one-turn request by calling the one dummy tool offered, (3) the assistant's own
/// <c>squid_get_context</c> tool runs as the person testing, and the model then answers a turn that carries its result: the turn replays the model's real answer of check 2, provider state included, so a model that thinks is not refused for a missing thinking block. A check that cannot run because an earlier one failed says so.
/// Every request carries what a run sends: the connection's extra request fields and output limit.
/// </summary>
public sealed class AssistantModelConnectionTester(IAssistantContextProbe contextProbe) : IAssistantModelConnectionTester
{
    public const string ConnectionCheckName = "Endpoint and API key";
    public const string ToolCallCheckName = "Tool calling";
    public const string ContextCheckName = "Reading Squid";
    public const string ProbeToolName = "echo";

    private const string ProbeSystemPrompt = "You are a connection test. Do exactly what the user asks and nothing else.";
    private const string ProbeUserText = "Call the echo tool with the text \"ping\".";
    private const int MaxContextChars = 4000;
    private const string ProbeSchema = "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}},\"required\":[\"text\"]}";

    public async Task<AssistantModelConnectionTestResult> TestAsync(IModelClient client, ModelConnection connection, CancellationToken ct)
    {
        try
        {
            var answer = await RunProbeAsync(client, connection, ct).ConfigureAwait(false);

            if (!answer.Message.ToolCalls.Any(c => c.Name == ProbeToolName)) return Build(Passed(ConnectionCheckName), ToolNotCalled(), NotRun(ContextCheckName, "the tool-calling check failed"));

            return Build(Passed(ConnectionCheckName), Passed(ToolCallCheckName), await CheckContextAsync(client, connection, answer.Message, ct).ConfigureAwait(false));
        }
        catch (ModelCallException ex)
        {
            Log.Warning("Assistant model connection test failed: {Failure} (status {StatusCode})", ex.GetType().Name, ex.StatusCode);

            return Build(Failed(ConnectionCheckName, ex.Message, SuggestionFor(ex)), NotRun(ToolCallCheckName, "the connection check failed"), NotRun(ContextCheckName, "the connection check failed"));
        }
    }

    // The tool runs as the person testing; the model then answers a turn that holds the result, which proves the whole loop a conversation uses.
    private async Task<AssistantModelCheckResult> CheckContextAsync(IModelClient client, ModelConnection connection, ModelMessage probeAnswer, CancellationToken ct)
    {
        var read = await contextProbe.ReadAsync(ct).ConfigureAwait(false);

        if (!read.Succeeded) return Failed(ContextCheckName, read.Reason, "Test as a person who is a member of a space where the assistant is allowed, then test again.");

        try
        {
            await AnswerAsync(client, connection, probeAnswer, read.Text, ct).ConfigureAwait(false);

            return Passed(ContextCheckName);
        }
        catch (ModelCallException ex)
        {
            Log.Warning("Assistant model context check failed: {Failure} (status {StatusCode})", ex.GetType().Name, ex.StatusCode);

            return Failed(ContextCheckName, $"The model could not answer a turn that held the tool's result: {ex.Message}", SuggestionFor(ex));
        }
    }

    private static async Task AnswerAsync(IModelClient client, ModelConnection connection, ModelMessage probeAnswer, string contextText, CancellationToken ct)
    {
        await foreach (var _ in client.StreamAsync(connection, BuildContextRequest(probeAnswer, contextText, connection), ct).ConfigureAwait(false))
        {
        }
    }

    // The model's own answer goes back exactly as it gave it (its provider state too), each of its calls answered with the context the assistant read.
    private static ModelRequest BuildContextRequest(ModelMessage probeAnswer, string contextText, ModelConnection connection)
    {
        var all = contextText ?? string.Empty;
        var text = all.Length <= MaxContextChars ? all : all[..MaxContextChars];
        var results = probeAnswer.ToolCalls.Select(c => ModelMessage.FromToolResult(c.Id, text));

        return new ModelRequest
        {
            SystemPrompt = ProbeSystemPrompt,
            Messages = [ModelMessage.FromUser(ProbeUserText), probeAnswer, .. results],
            Tools = [ProbeTool],
            MaxOutputTokens = connection.MaxOutputTokens ?? 0
        };
    }

    private static async Task<ModelFinished> RunProbeAsync(IModelClient client, ModelConnection connection, CancellationToken ct)
    {
        ModelFinished finished = null;

        await foreach (var ev in client.StreamAsync(connection, BuildProbeRequest(connection), ct).ConfigureAwait(false))
            finished = ev as ModelFinished ?? finished;

        return finished ?? throw new ModelResponseInvalidException("the stream ended without a final event");
    }

    private static readonly ModelToolDefinition ProbeTool = new(ProbeToolName, "Returns the text it is given.", ProbeSchema);

    private static ModelRequest BuildProbeRequest(ModelConnection connection) => new()
    {
        SystemPrompt = ProbeSystemPrompt,
        Messages = [ModelMessage.FromUser(ProbeUserText)],
        Tools = [ProbeTool],
        MaxOutputTokens = connection.MaxOutputTokens ?? 0
    };

    private static AssistantModelConnectionTestResult Build(params AssistantModelCheckResult[] checks) => new() { Passed = checks.All(c => c.Passed), Checks = checks.ToList() };

    private static AssistantModelCheckResult Passed(string name) => new() { Name = name, Passed = true, Reason = PassedReason(name) };

    private static string PassedReason(string name) => name switch
    {
        ConnectionCheckName => "The endpoint answered and accepted the key.",
        ToolCallCheckName => "The model called the test tool.",
        _ => "The assistant read the Squid context as you, and the model answered a turn that held it."
    };

    private static AssistantModelCheckResult NotRun(string name, string because) => Failed(name, $"Not run, because {because}.", "Fix the check above first.");

    private static AssistantModelCheckResult ToolNotCalled() => Failed(ToolCallCheckName, "The model answered but did not call the test tool.", "This model did not call the tool; pick a model that supports tool calling.");

    private static AssistantModelCheckResult Failed(string name, string reason, string suggestion) => new() { Name = name, Passed = false, Reason = reason, Suggestion = suggestion };

    private static string SuggestionFor(ModelCallException ex) => ex switch
    {
        ModelUnauthorizedException => "Check the API key, and that it is allowed to use this model.",
        ModelNotFoundException => "Check the endpoint URL (the request path is added for you) and the model name.",
        ModelRateLimitedException => "Wait a moment and test again, or check the account's quota.",
        ModelServerErrorException => "Try again later and check the provider's status page.",
        ModelRedirectedException => "The endpoint redirects somewhere else, and the assistant never follows a redirect (it would send the key and the conversation on). Use the address it redirects to as the endpoint.",
        ModelUnreachableException or ModelConnectionLostException => "Check the endpoint address, that this server can reach it, and that no proxy or firewall blocks it.",
        _ => "Check that the wire format matches what the endpoint speaks (OpenAI-compatible or Anthropic)."
    };
}
