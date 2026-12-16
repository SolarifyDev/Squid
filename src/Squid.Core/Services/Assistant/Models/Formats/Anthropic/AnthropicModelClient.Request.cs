using System.Text.Json.Nodes;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Models.Formats.Anthropic;

public sealed partial class AnthropicModelClient
{
    /// <summary>The API requires <c>max_tokens</c>, so a request that sets none gets this.</summary>
    public const int DefaultMaxOutputTokens = 16000;

    /// <summary>The top-level request field of automatic prompt caching. Removable through the settings' extra request fields (<c>{"cache_control": null}</c>) for an endpoint that rejects it.</summary>
    public const string CacheControlField = "cache_control";

    public static string BuildRequestJson(string model, ModelRequest request, JsonObject extraFields = null)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = request.MaxOutputTokens > 0 ? request.MaxOutputTokens : DefaultMaxOutputTokens,
            ["stream"] = true,
            [CacheControlField] = new JsonObject { ["type"] = "ephemeral" }
        };

        if (!string.IsNullOrEmpty(request.SystemPrompt)) body["system"] = request.SystemPrompt;

        body["messages"] = BuildMessages(request.Messages);

        if (request.Tools.Count > 0) body["tools"] = BuildTools(request.Tools);

        return ModelRequestFields.Merge(body, extraFields).ToJsonString();
    }

    // The results of parallel tool calls must all sit in ONE user message, so consecutive tool results are folded together.
    private static JsonArray BuildMessages(IReadOnlyList<ModelMessage> messages)
    {
        var result = new JsonArray();

        foreach (var message in messages.Where(m => !m.IsEmptyAssistant))
        {
            if (message.Role == ModelRole.ToolResult && result.LastOrDefault() is JsonObject { } last && IsToolResultMessage(last))
                ((JsonArray)last["content"]).Add(BuildToolResult(message));
            else
                result.Add(BuildMessage(message));
        }

        return result;
    }

    private static bool IsToolResultMessage(JsonObject message) => message["role"]?.GetValue<string>() == "user" && message["content"] is JsonArray blocks && blocks.Count > 0 && blocks[0]?["type"]?.GetValue<string>() == "tool_result";

    private static JsonObject BuildMessage(ModelMessage message) => message.Role switch
    {
        ModelRole.Assistant => new JsonObject { ["role"] = "assistant", ["content"] = BuildAssistantBlocks(message) },
        ModelRole.ToolResult => new JsonObject { ["role"] = "user", ["content"] = new JsonArray(BuildToolResult(message)) },
        _ => new JsonObject { ["role"] = "user", ["content"] = message.Text ?? string.Empty }
    };

    private static JsonArray BuildAssistantBlocks(ModelMessage message)
    {
        var blocks = new JsonArray();

        if (!string.IsNullOrEmpty(message.Text)) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = message.Text });

        foreach (var call in message.ToolCalls)
            blocks.Add(new JsonObject { ["type"] = "tool_use", ["id"] = call.Id, ["name"] = call.Name, ["input"] = JsonNode.Parse(call.ArgumentsJson) });

        return blocks;
    }

    private static JsonObject BuildToolResult(ModelMessage message)
    {
        var block = new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = message.ToolCallId, ["content"] = message.Text ?? string.Empty };

        if (message.IsError) block["is_error"] = true;

        return block;
    }

    private static JsonArray BuildTools(IReadOnlyList<ModelToolDefinition> tools)
    {
        return new JsonArray(tools.Select(tool => (JsonNode)new JsonObject { ["name"] = tool.Name, ["description"] = tool.Description, ["input_schema"] = JsonNode.Parse(tool.InputSchemaJson) }).ToArray());
    }
}
