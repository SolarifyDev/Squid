using System.Text.Json.Nodes;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Models.Formats.OpenAiChat;

public sealed partial class OpenAiChatModelClient
{
    /// <summary>
    /// The request body. <c>max_tokens</c> (not <c>max_completion_tokens</c>) is what DeepSeek, Ollama, Gemini and gateways accept; <c>stream_options.include_usage</c>
    /// makes the server send the token usage in a final chunk. <paramref name="extraFields"/> (the settings' extra request fields) are merged last.
    /// </summary>
    public static string BuildRequestJson(string model, ModelRequest request, JsonObject extraFields = null)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = BuildMessages(request),
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true }
        };

        if (request.MaxOutputTokens > 0) body["max_tokens"] = request.MaxOutputTokens;

        if (request.Tools.Count > 0) body["tools"] = BuildTools(request.Tools);

        return ModelRequestFields.Merge(body, extraFields).ToJsonString();
    }

    private static JsonArray BuildMessages(ModelRequest request)
    {
        var messages = new JsonArray();

        if (!string.IsNullOrEmpty(request.SystemPrompt)) messages.Add(new JsonObject { ["role"] = "system", ["content"] = request.SystemPrompt });

        foreach (var message in request.Messages.Where(m => !m.IsEmptyAssistant)) messages.Add(BuildMessage(message));

        return messages;
    }

    private static JsonObject BuildMessage(ModelMessage message) => message.Role switch
    {
        ModelRole.Assistant => BuildAssistantMessage(message),
        ModelRole.ToolResult => new JsonObject { ["role"] = "tool", ["tool_call_id"] = message.ToolCallId, ["content"] = message.Text ?? string.Empty },
        _ => new JsonObject { ["role"] = "user", ["content"] = message.Text ?? string.Empty }
    };

    private static JsonObject BuildAssistantMessage(ModelMessage message)
    {
        var json = new JsonObject { ["role"] = "assistant", ["content"] = string.IsNullOrEmpty(message.Text) ? null : message.Text };

        if (message.ToolCalls.Count > 0) json["tool_calls"] = new JsonArray(message.ToolCalls.Select(BuildToolCall).ToArray<JsonNode>());

        return json;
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
