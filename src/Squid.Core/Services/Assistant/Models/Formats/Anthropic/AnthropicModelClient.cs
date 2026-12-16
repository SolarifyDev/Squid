using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Models.Formats.Anthropic;

/// <summary>
/// The Anthropic Messages format. Wire format followed (request body, tool_use and tool_result blocks, server-sent streaming events including
/// <c>input_json_delta</c> and error events): https://docs.anthropic.com/en/api/messages ,
/// https://docs.anthropic.com/en/docs/build-with-claude/tool-use and https://docs.anthropic.com/en/docs/build-with-claude/streaming
/// (now at https://platform.claude.com/docs/en/build-with-claude/streaming).
/// </summary>
public sealed partial class AnthropicModelClient(ModelHttp http) : IModelClient, IScopedDependency
{
    public const string KindName = "anthropic";

    public const string ApiVersion = "2023-06-01";

    public string Kind => KindName;

    public AssistantModelFormatDescriptor Describe() => new()
    {
        Kind = KindName,
        DisplayName = "Anthropic (Messages)",
        Description = "Claude models through the Anthropic Messages API, or a gateway that speaks it.",
        Fields =
        [
            new AssistantModelFieldDescriptor { Key = "endpoint", Label = "Endpoint", Kind = AssistantModelFieldKind.Text, Required = true, Default = "https://api.anthropic.com", Placeholder = "https://api.anthropic.com", HelpText = "The base URL; /v1/messages is added to it." },
            new AssistantModelFieldDescriptor { Key = "apiKey", Label = "API key", Kind = AssistantModelFieldKind.Secret, Required = true, HelpText = "Sent as the x-api-key header. Stored encrypted and never shown again." },
            new AssistantModelFieldDescriptor { Key = "model", Label = "Model", Kind = AssistantModelFieldKind.Text, Required = true, Placeholder = "claude-sonnet-5-5", HelpText = "The model name exactly as the provider lists it." }
        ],
        Options = AssistantModelOptionCatalog.Describe()
    };

    public async IAsyncEnumerable<ModelStreamEvent> StreamAsync(ModelConnection connection, ModelRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var parser = new AnthropicStreamParser(connection.Model);

        await foreach (var sse in http.PostEventsAsync(connection, BuildUrl(connection.Endpoint), BuildHeaders(connection), BuildRequestJson(connection.Model, request, connection.ExtraRequestFields), ct).ConfigureAwait(false))
        {
            foreach (var ev in parser.Feed(sse)) yield return ev;

            if (parser.IsDone) break;
        }

        foreach (var ev in parser.End()) yield return ev;
    }

    // An endpoint written as ".../v1" (the way OpenAI-style bases are) must not become ".../v1/v1/messages".
    public static string BuildUrl(string endpoint) => endpoint.TrimEnd('/').EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? ModelHttp.CombineUrl(endpoint, "messages") : ModelHttp.CombineUrl(endpoint, "v1/messages");

    private static IReadOnlyDictionary<string, string> BuildHeaders(ModelConnection connection)
    {
        return new Dictionary<string, string> { ["x-api-key"] = connection.ApiKey ?? string.Empty, ["anthropic-version"] = ApiVersion };
    }
}
