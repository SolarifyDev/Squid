using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Models.Formats.OpenAiChat;

/// <summary>
/// The OpenAI-compatible Chat Completions format: OpenAI, DeepSeek, Gemini's OpenAI-compatible endpoint, Ollama and most gateways.
/// Wire format followed (request body, tool calling, streaming chunks, the final usage chunk, the <c>[DONE]</c> sentinel):
/// https://platform.openai.com/docs/api-reference/chat/create , https://platform.openai.com/docs/api-reference/chat-streaming and
/// https://platform.openai.com/docs/guides/function-calling (tool calls stream as <c>delta.tool_calls[index]</c> with the id and name on the first
/// fragment and the JSON arguments in pieces).
/// </summary>
public sealed partial class OpenAiChatModelClient(ModelHttp http) : IModelClient, IScopedDependency
{
    public const string KindName = "openai-chat";

    /// <summary>DeepSeek's field for the thinking of a message, in a streamed delta and in the assistant message sent back.</summary>
    public const string ReasoningField = "reasoning_content";

    public string Kind => KindName;

    public AssistantModelFormatDescriptor Describe() => new()
    {
        Kind = KindName,
        DisplayName = "OpenAI-compatible (Chat Completions)",
        Description = "OpenAI, DeepSeek, Gemini's OpenAI-compatible endpoint, Ollama and gateways that speak /chat/completions.",
        Fields =
        [
            new AssistantModelFieldDescriptor { Key = "endpoint", Label = "Endpoint", Kind = AssistantModelFieldKind.Text, Required = true, Default = "https://api.openai.com/v1", Placeholder = "https://api.deepseek.com", HelpText = "The base URL; /chat/completions is added to it." },
            new AssistantModelFieldDescriptor { Key = "apiKey", Label = "API key", Kind = AssistantModelFieldKind.Secret, Required = false, HelpText = "Sent as a bearer token. Leave empty for a local server that needs none. Stored encrypted and never shown again." },
            new AssistantModelFieldDescriptor { Key = "model", Label = "Model", Kind = AssistantModelFieldKind.Text, Required = true, Placeholder = "gpt-4o", HelpText = "The model name exactly as the provider lists it. It must support tool calling." }
        ],
        Options = AssistantModelOptionCatalog.Describe()
    };

    public async IAsyncEnumerable<ModelStreamEvent> StreamAsync(ModelConnection connection, ModelRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var parser = new OpenAiChatStreamParser(connection.Model);
        var url = ModelHttp.CombineUrl(connection.Endpoint, "chat/completions");

        await foreach (var sse in http.PostEventsAsync(connection, url, BuildHeaders(connection), BuildRequestJson(connection.Model, request, connection.ExtraRequestFields), ct).ConfigureAwait(false))
        {
            foreach (var ev in parser.Feed(sse)) yield return ev;

            if (parser.IsDone) break;
        }

        foreach (var ev in parser.End()) yield return ev;
    }

    private static IReadOnlyDictionary<string, string> BuildHeaders(ModelConnection connection)
    {
        return string.IsNullOrEmpty(connection.ApiKey) ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Authorization"] = $"Bearer {connection.ApiKey}" };
    }
}
