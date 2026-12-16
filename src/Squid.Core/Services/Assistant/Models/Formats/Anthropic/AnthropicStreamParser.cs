using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Models.Formats.Anthropic;

/// <summary>
/// Turns the events of a streamed Messages answer into <see cref="ModelStreamEvent"/>s. A tool call is a <c>tool_use</c> content block whose input arrives as
/// <c>input_json_delta</c> fragments; it is reported at the block's <c>content_block_stop</c>. Thinking blocks (<c>thinking_delta</c>, then one <c>signature_delta</c>; <c>redacted_thinking</c> whole) are never answer text: they are kept,
/// in order, as the message's provider state, because within a tool-use turn they must go back unmodified (https://platform.claude.com/docs/en/build-with-claude/thinking#preserving-thinking-blocks).
/// </summary>
public sealed class AnthropicStreamParser(string model = null)
{
    private readonly Dictionary<int, PendingToolUse> _toolUses = new();
    private readonly StringBuilder _text = new();
    private readonly List<ModelToolCall> _completed = new();
    private readonly List<ThinkingBlock> _thinking = new();
    private readonly Dictionary<int, ThinkingBlock> _openThinking = new();

    private int _stateChars;

    // input_tokens excludes what was read from or written to the cache (https://platform.claude.com/docs/en/build-with-claude/prompt-caching#tracking-cache-performance), so the three are kept apart and summed.
    private int _inputTokens;
    private int _cacheWriteTokens;
    private int _cacheReadTokens;
    private int _outputTokens;
    private string _stopReason;

    public bool IsDone { get; private set; }

    public IEnumerable<ModelStreamEvent> Feed(SseEvent sse)
    {
        try
        {
            return FeedCore(sse);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException && ex is not ModelCallException)
        {
            // A field of the wrong type (GetValue, AsArray) is the provider's answer being malformed, not a bug here.
            throw new ModelResponseInvalidException("a event of the stream has an unexpected shape");
        }
    }

    private IEnumerable<ModelStreamEvent> FeedCore(SseEvent sse)
    {
        var data = Parse(sse.Data);

        return (data["type"]?.GetValue<string>() ?? sse.Event) switch
        {
            "message_start" => Started(data),
            "content_block_start" => BlockStarted(data),
            "content_block_delta" => BlockDelta(data),
            "content_block_stop" => BlockStopped(data),
            "message_delta" => MessageDelta(data),
            "message_stop" => Stopped(),
            "error" => throw MapError(data),
            _ => []
        };
    }

    /// <summary>Call once the stream is over: yields the <see cref="ModelFinished"/>, or throws when the answer never finished.</summary>
    public IEnumerable<ModelStreamEvent> End()
    {
        if (_stopReason == null)
            throw new ModelResponseInvalidException("the stream ended before the answer finished");

        var message = ModelMessage.FromAssistant(_text.Length == 0 ? null : _text.ToString(), _completed.ToList(), BuildProviderState());

        return [new ModelFinished(message, MapStopReason(), new ModelUsage(_inputTokens + _cacheWriteTokens + _cacheReadTokens, _outputTokens))];
    }

    private static JsonNode Parse(string data)
    {
        try
        {
            return JsonNode.Parse(data) ?? throw new ModelResponseInvalidException("an empty event in the stream");
        }
        catch (JsonException)
        {
            throw new ModelResponseInvalidException("an event of the stream is not JSON");
        }
    }

    private IEnumerable<ModelStreamEvent> Started(JsonNode data)
    {
        ReadUsage(data["message"]?["usage"]);

        return [];
    }

    private ModelProviderState BuildProviderState()
    {
        if (_thinking.Count == 0) return null;

        var blocks = new JsonArray(_thinking.Select(b => (JsonNode)b.ToJson()).ToArray());

        return new ModelProviderState(Kind, model, blocks.ToJsonString());
    }

    private const string Kind = "anthropic";

    private IEnumerable<ModelStreamEvent> BlockStarted(JsonNode data)
    {
        var block = data["content_block"];

        if (block?["type"]?.GetValue<string>() == "tool_use") StartToolUse(IndexOf(data), block);

        if (block?["type"]?.GetValue<string>() is "thinking" or "redacted_thinking") StartThinking(IndexOf(data), block);

        var initialText = block?["type"]?.GetValue<string>() == "text" ? block["text"]?.GetValue<string>() : null;

        return TextEvent(initialText);
    }

    private IEnumerable<ModelStreamEvent> BlockDelta(JsonNode data)
    {
        var delta = data["delta"];

        switch (delta?["type"]?.GetValue<string>())
        {
            case "text_delta":
                return TextEvent(delta["text"]?.GetValue<string>());
            case "input_json_delta" when _toolUses.TryGetValue(IndexOf(data), out var toolUse):
                AppendInput(toolUse, delta["partial_json"]?.GetValue<string>());
                return [];
            case "thinking_delta" when _openThinking.TryGetValue(IndexOf(data), out var thinking):
                Keep(thinking.Thinking, delta["thinking"]?.GetValue<string>());
                return [];
            case "signature_delta" when _openThinking.TryGetValue(IndexOf(data), out var signed):
                signed.Signature = Keep(signed.Signature, delta["signature"]?.GetValue<string>());
                return [];
            default:
                return [];
        }
    }

    private void StartToolUse(int index, JsonNode block)
    {
        ModelStreamLimits.EnsureAnotherToolCallFits(_toolUses.Count + _completed.Count);

        _toolUses[index] = new PendingToolUse(block["id"]?.GetValue<string>(), block["name"]?.GetValue<string>());
    }

    private void StartThinking(int index, JsonNode block)
    {
        var redacted = block["type"]?.GetValue<string>() == "redacted_thinking";
        var kept = new ThinkingBlock(redacted) { Signature = Keep(string.Empty, block["signature"]?.GetValue<string>()), Data = redacted ? Keep(string.Empty, block["data"]?.GetValue<string>()) : null };

        Keep(kept.Thinking, block["thinking"]?.GetValue<string>());

        _thinking.Add(kept);

        if (!redacted) _openThinking[index] = kept;
    }

    // What is kept of the thinking counts with the answer's text towards the size limit.
    private void Keep(StringBuilder into, string added)
    {
        if (string.IsNullOrEmpty(added)) return;

        ModelStreamLimits.EnsureAnswerTextFits(_text.Length + _stateChars, added.Length);

        _stateChars += added.Length;
        into.Append(added);
    }

    private string Keep(string kept, string added)
    {
        if (string.IsNullOrEmpty(added)) return kept;

        ModelStreamLimits.EnsureAnswerTextFits(_text.Length + _stateChars, added.Length);

        _stateChars += added.Length;

        return kept + added;
    }

    private static void AppendInput(PendingToolUse toolUse, string fragment)
    {
        ModelStreamLimits.EnsureToolArgumentsFit(toolUse.Input.Length, fragment?.Length ?? 0);

        toolUse.Input.Append(fragment);
    }

    private IEnumerable<ModelStreamEvent> TextEvent(string text)
    {
        if (string.IsNullOrEmpty(text)) return [];

        ModelStreamLimits.EnsureAnswerTextFits(_text.Length, text.Length);

        _text.Append(text);

        return [new ModelTextDelta(text)];
    }

    private IEnumerable<ModelStreamEvent> BlockStopped(JsonNode data)
    {
        _openThinking.Remove(IndexOf(data));

        if (!_toolUses.Remove(IndexOf(data), out var toolUse)) return [];

        var call = toolUse.Complete();

        _completed.Add(call);

        return [new ModelToolCallCompleted(call)];
    }

    private IEnumerable<ModelStreamEvent> MessageDelta(JsonNode data)
    {
        _stopReason = data["delta"]?["stop_reason"]?.GetValue<string>() ?? _stopReason;
        ReadUsage(data["usage"]);

        return [];
    }

    // The figures of message_delta are cumulative, so a field it carries replaces what message_start said; a field it leaves out keeps it.
    private void ReadUsage(JsonNode usage)
    {
        _inputTokens = usage?["input_tokens"]?.GetValue<int>() ?? _inputTokens;
        _cacheWriteTokens = usage?["cache_creation_input_tokens"]?.GetValue<int>() ?? _cacheWriteTokens;
        _cacheReadTokens = usage?["cache_read_input_tokens"]?.GetValue<int>() ?? _cacheReadTokens;
        _outputTokens = usage?["output_tokens"]?.GetValue<int>() ?? _outputTokens;
    }

    private IEnumerable<ModelStreamEvent> Stopped()
    {
        IsDone = true;

        return [];
    }

    private static int IndexOf(JsonNode data) => data["index"]?.GetValue<int>() ?? 0;

    // The error types of https://docs.anthropic.com/en/api/errors, as the same exceptions an HTTP status would have produced.
    private static ModelCallException MapError(JsonNode data) => data["error"]?["type"]?.GetValue<string>() switch
    {
        "authentication_error" => new ModelUnauthorizedException(401),
        "permission_error" => new ModelUnauthorizedException(403),
        "not_found_error" => new ModelNotFoundException(),
        "rate_limit_error" => new ModelRateLimitedException(),
        _ => new ModelServerErrorException(null)
    };

    private ModelStopReason MapStopReason() => _stopReason switch
    {
        "end_turn" or "stop_sequence" => ModelStopReason.EndTurn,
        "tool_use" => ModelStopReason.ToolUse,
        "max_tokens" => ModelStopReason.MaxTokens,
        _ => ModelStopReason.Other
    };

    private sealed class ThinkingBlock(bool redacted)
    {
        public StringBuilder Thinking { get; } = new();

        public string Signature { get; set; } = string.Empty;

        public string Data { get; init; }

        public JsonObject ToJson() => redacted ? new JsonObject { ["type"] = "redacted_thinking", ["data"] = Data } : new JsonObject { ["type"] = "thinking", ["thinking"] = Thinking.ToString(), ["signature"] = Signature };
    }

    private sealed class PendingToolUse(string id, string name)
    {
        public StringBuilder Input { get; } = new();

        public ModelToolCall Complete()
        {
            if (string.IsNullOrEmpty(name)) throw new ModelResponseInvalidException("a tool call has no name");

            return ModelToolArguments.ToCall(id, name, Input.ToString());
        }
    }
}
