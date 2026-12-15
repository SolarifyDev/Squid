using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

/// <summary>
/// Two checks from one request: (1) the endpoint answers and accepts the key, (2) the model answers a one-turn request by calling the one dummy tool
/// offered. The full "read the Squid context" check comes with the tools themselves.
/// </summary>
public sealed class AssistantModelConnectionTester() : IAssistantModelConnectionTester
{
    public const string ConnectionCheckName = "Endpoint and API key";
    public const string ToolCallCheckName = "Tool calling";
    public const string ProbeToolName = "echo";

    private const string ProbeSystemPrompt = "You are a connection test. Do exactly what the user asks and nothing else.";
    private const string ProbeUserText = "Call the echo tool with the text \"ping\".";
    private const string ProbeSchema = "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}},\"required\":[\"text\"]}";

    public async Task<AssistantModelConnectionTestResult> TestAsync(IModelClient client, ModelConnection connection, CancellationToken ct)
    {
        try
        {
            var calledTool = await RunProbeAsync(client, connection, ct).ConfigureAwait(false);

            return Build(Passed(ConnectionCheckName), calledTool ? Passed(ToolCallCheckName) : ToolNotCalled());
        }
        catch (ModelCallException ex)
        {
            Log.Warning("Assistant model connection test failed: {Failure} (status {StatusCode})", ex.GetType().Name, ex.StatusCode);

            return Build(Failed(ConnectionCheckName, ex.Message, SuggestionFor(ex)), Failed(ToolCallCheckName, "Not run, because the connection check failed.", "Fix the connection check first."));
        }
    }

    private static async Task<bool> RunProbeAsync(IModelClient client, ModelConnection connection, CancellationToken ct)
    {
        var calledTool = false;

        await foreach (var ev in client.StreamAsync(connection, BuildProbeRequest(), ct).ConfigureAwait(false))
            calledTool |= ev is ModelToolCallCompleted { Call.Name: ProbeToolName };

        return calledTool;
    }

    private static ModelRequest BuildProbeRequest() => new()
    {
        SystemPrompt = ProbeSystemPrompt,
        Messages = [ModelMessage.FromUser(ProbeUserText)],
        Tools = [new ModelToolDefinition(ProbeToolName, "Returns the text it is given.", ProbeSchema)],
        MaxOutputTokens = 256
    };

    private static AssistantModelConnectionTestResult Build(params AssistantModelCheckResult[] checks) => new() { Passed = checks.All(c => c.Passed), Checks = checks.ToList() };

    private static AssistantModelCheckResult Passed(string name) => new() { Name = name, Passed = true, Reason = name == ConnectionCheckName ? "The endpoint answered and accepted the key." : "The model called the test tool." };

    private static AssistantModelCheckResult ToolNotCalled() => Failed(ToolCallCheckName, "The model answered but did not call the test tool.", "This model did not call the tool; pick a model that supports tool calling.");

    private static AssistantModelCheckResult Failed(string name, string reason, string suggestion) => new() { Name = name, Passed = false, Reason = reason, Suggestion = suggestion };

    private static string SuggestionFor(ModelCallException ex) => ex switch
    {
        ModelUnauthorizedException => "Check the API key, and that it is allowed to use this model.",
        ModelNotFoundException => "Check the endpoint URL (the request path is added for you) and the model name.",
        ModelRateLimitedException => "Wait a moment and test again, or check the account's quota.",
        ModelServerErrorException => "Try again later and check the provider's status page.",
        ModelUnreachableException => "Check the endpoint address, that this server can reach it, and that no proxy or firewall blocks it.",
        _ => "Check that the wire format matches what the endpoint speaks (OpenAI-compatible or Anthropic)."
    };
}
