using System.Text.Json.Nodes;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Models.Formats.OpenAiChat;

public sealed partial class OpenAiChatModelClient
{
    /// <summary>
    /// The request body. The output limit is <c>max_tokens</c>: DeepSeek documents only that field (https://api-docs.deepseek.com/api/create-chat-completion) and Ollama accepts it
    /// (https://docs.ollama.com/api/openai-compatibility). OpenAI deprecated it and its reasoning models refuse it for <c>max_completion_tokens</c> (https://developers.openai.com/api/reference/resources/chat), so
    /// no one field serves both; the extra request fields swap it (<c>{"max_tokens": null, "max_completion_tokens": N}</c>). <c>stream_options.include_usage</c> makes the server send the token usage in a final chunk. <paramref name="extraFields"/> (the settings' extra request fields) are merged last.
    /// </summary>
    public static string BuildRequestJson(string model, ModelRequest request, JsonObject extraFields = null)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = BuildMessages(request, model),
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true }
        };

        if (request.MaxOutputTokens > 0) body["max_tokens"] = request.MaxOutputTokens;

        if (request.Tools.Count > 0) body["tools"] = BuildTools(request.Tools);

        return ModelRequestFields.Merge(body, extraFields).ToJsonString();
    }

    private static JsonArray BuildMessages(ModelRequest request, string model)
    {
        var messages = new JsonArray();

        if (!string.IsNullOrEmpty(request.SystemPrompt)) messages.Add(new JsonObject { ["role"] = "system", ["content"] = request.SystemPrompt });

        foreach (var message in request.Messages.Where(m => !m.IsEmptyAssistant)) messages.Add(BuildMessage(message, model));

        return messages;
    }

    private static JsonObject BuildMessage(ModelMessage message, string model) => message.Role switch
    {
        ModelRole.Assistant => BuildAssistantMessage(message, model),
        ModelRole.ToolResult => new JsonObject { ["role"] = "tool", ["tool_call_id"] = message.ToolCallId, ["content"] = message.Text ?? string.Empty },
        _ => new JsonObject { ["role"] = "user", ["content"] = message.Text ?? string.Empty }
    };

    // DeepSeek: with tools, the reasoning_content of every assistant message must be passed back in all subsequent requests, or the API answers 400 (https://api-docs.deepseek.com/guides/thinking_mode).
    // Only the state this format wrote for this model goes back; anything else, or state that cannot be read, is left out.
    private static JsonObject BuildAssistantMessage(ModelMessage message, string model)
    {
        var json = new JsonObject { ["role"] = "assistant", ["content"] = string.IsNullOrEmpty(message.Text) ? null : message.Text };

        if (ReasoningOf(message.ProviderState, model) is { } reasoning) json[ReasoningField] = reasoning;

        if (message.ToolCalls.Count > 0) json["tool_calls"] = new JsonArray(message.ToolCalls.Select(BuildToolCall).ToArray<JsonNode>());

        return json;
    }

    private static string ReasoningOf(ModelProviderState state, string model)
    {
        if (state is not { } own || own.Format != KindName || own.Model != model || own.Data == null) return null;

        try
        {
            return (JsonNode.Parse(own.Data) as JsonObject)?[ReasoningField]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static JsonObject BuildToolCall(ModelToolCall call) => new()
    {
        ["id"] = call.Id,
        ["type"] = "function",
        ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = call.ArgumentsJson }
    };

    private static JsonArray BuildTools(IReadOnlyList<ModelToolDefinition> tools)
    {
        return new JsonArray(tools.Select(tool => (JsonNode)new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = tool.Name, ["description"] = tool.Description, ["parameters"] = JsonNode.Parse(tool.InputSchemaJson) }
        }).ToArray());
    }
}
