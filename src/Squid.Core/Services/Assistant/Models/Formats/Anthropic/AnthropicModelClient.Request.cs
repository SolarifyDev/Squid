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

        body["messages"] = BuildMessages(request.Messages, model);

        if (request.Tools.Count > 0) body["tools"] = BuildTools(request.Tools);

        return ModelRequestFields.Merge(body, extraFields).ToJsonString();
    }

    // The results of parallel tool calls must all sit in ONE user message, so consecutive tool results are folded together.
    private static JsonArray BuildMessages(IReadOnlyList<ModelMessage> messages, string model)
    {
        var result = new JsonArray();
        var turnStart = IndexOfLastUserMessage(messages);

        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];

            if (message.IsEmptyAssistant) continue;

            if (message.Role == ModelRole.ToolResult && result.LastOrDefault() is JsonObject { } last && IsToolResultMessage(last))
                ((JsonArray)last["content"]).Add(BuildToolResult(message));
            else
                result.Add(BuildMessage(message, i > turnStart ? model : null));
        }

        return result;
    }

    // Thinking blocks are required back within a tool-use turn, and may be left out of earlier turns ("Allowed: outside tool use, omit prior turns' thinking",
    // https://platform.claude.com/docs/en/build-with-claude/thinking#preserving-thinking-blocks). They are also bound to what came before them, so a turn that was trimmed or shortened since would
    // fail the prefix check (https://platform.claude.com/docs/en/build-with-claude/preserved-thinking/prefix-checks): only the turn in progress, after the last user message, sends them.
    private static int IndexOfLastUserMessage(IReadOnlyList<ModelMessage> messages)
    {
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role == ModelRole.User) return i;
        }

        return -1;
    }

    private static bool IsToolResultMessage(JsonObject message) => message["role"]?.GetValue<string>() == "user" && message["content"] is JsonArray blocks && blocks.Count > 0 && blocks[0]?["type"]?.GetValue<string>() == "tool_result";

    // thinkingModel: the model to send the message's thinking to, or null to send none.
    private static JsonObject BuildMessage(ModelMessage message, string thinkingModel) => message.Role switch
    {
        ModelRole.Assistant => new JsonObject { ["role"] = "assistant", ["content"] = BuildAssistantBlocks(message, thinkingModel) },
        ModelRole.ToolResult => new JsonObject { ["role"] = "user", ["content"] = new JsonArray(BuildToolResult(message)) },
        _ => new JsonObject { ["role"] = "user", ["content"] = message.Text ?? string.Empty }
    };

    private static JsonArray BuildAssistantBlocks(ModelMessage message, string thinkingModel)
    {
        var blocks = ThinkingBlocksOf(message.ProviderState, thinkingModel);

        if (!string.IsNullOrEmpty(message.Text)) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = message.Text });

        foreach (var call in message.ToolCalls)
            blocks.Add(new JsonObject { ["type"] = "tool_use", ["id"] = call.Id, ["name"] = call.Name, ["input"] = JsonNode.Parse(call.ArgumentsJson) });

        return blocks;
    }

    // The blocks of this format's state for this model, or none: foreign state is never sent, and state that cannot be read is dropped rather than failing the request.
    private static JsonArray ThinkingBlocksOf(ModelProviderState state, string model)
    {
        if (model == null || state is not { } own || own.Format != KindName || own.Model != model || own.Data == null) return new JsonArray();

        try
        {
            var blocks = JsonNode.Parse(own.Data) as JsonArray;

            return blocks != null && blocks.All(IsThinkingBlock) ? blocks.DeepClone().AsArray() : new JsonArray();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
        {
            return new JsonArray();
        }
    }

    private static bool IsThinkingBlock(JsonNode block) => block is JsonObject && block["type"]?.GetValue<string>() is "thinking" or "redacted_thinking";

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
