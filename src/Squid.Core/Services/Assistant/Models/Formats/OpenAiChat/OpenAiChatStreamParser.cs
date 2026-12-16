using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Models.Formats.OpenAiChat;

/// <summary>
/// Turns the chunks of a streamed Chat Completions answer into <see cref="ModelStreamEvent"/>s. A tool call arrives in fragments keyed by <c>index</c>
/// (id and name on the first, JSON arguments in pieces); they are assembled and reported when the choice finishes. The token usage arrives in a chunk
/// after the finish chunk, so the final <see cref="ModelFinished"/> is only produced by <see cref="End"/>. DeepSeek's thinking mode streams <c>delta.reasoning_content</c>: never answer text, kept as the message's provider
/// state because it must be passed back with tool calls (https://api-docs.deepseek.com/guides/thinking_mode).
/// </summary>
public sealed class OpenAiChatStreamParser(string model = null)
{
    private readonly SortedDictionary<int, PendingCall> _calls = new();
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _reasoning = new();
    private readonly List<ModelToolCall> _completed = new();

    private int? _lastSlot;
    private string _finishReason;
    private ModelUsage _usage = new(0, 0);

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
            throw new ModelResponseInvalidException("a chunk of the stream has an unexpected shape");
        }
    }

    private IEnumerable<ModelStreamEvent> FeedCore(SseEvent sse)
    {
        if (sse.Data.Trim() == "[DONE]")
        {
            IsDone = true;

            return [];
        }

        var chunk = ParseChunk(sse.Data);

        ThrowIfError(chunk);
        ReadUsage(chunk);

        return ReadChoice(chunk);
    }

    /// <summary>Call once the stream is over: yields the <see cref="ModelFinished"/>, or throws when the answer never finished.</summary>
    public IEnumerable<ModelStreamEvent> End()
    {
        if (_finishReason == null)
            throw new ModelResponseInvalidException("the stream ended before the answer finished");

        var text = _text.Length == 0 ? null : _text.ToString();
        var message = ModelMessage.FromAssistant(text, _completed.ToList(), BuildProviderState());

        return [new ModelFinished(message, MapStopReason(), _usage)];
    }

    private ModelProviderState BuildProviderState() => _reasoning.Length == 0 ? null : new ModelProviderState(OpenAiChatModelClient.KindName, model, new JsonObject { [OpenAiChatModelClient.ReasoningField] = _reasoning.ToString() }.ToJsonString());

    private static JsonNode ParseChunk(string data)
    {
        try
        {
            return JsonNode.Parse(data) ?? throw new ModelResponseInvalidException("an empty chunk in the stream");
        }
        catch (JsonException)
        {
            throw new ModelResponseInvalidException("a chunk of the stream is not JSON");
        }
    }

    private static void ThrowIfError(JsonNode chunk)
    {
        if (chunk["error"] is JsonObject) throw new ModelServerErrorException(null);
    }

    private void ReadUsage(JsonNode chunk)
    {
        if (chunk["usage"] is not JsonObject usage) return;

        _usage = new ModelUsage(usage["prompt_tokens"]?.GetValue<int>() ?? 0, usage["completion_tokens"]?.GetValue<int>() ?? 0);
    }

    private IEnumerable<ModelStreamEvent> ReadChoice(JsonNode chunk)
    {
        var choice = chunk["choices"]?.AsArray().FirstOrDefault();

        if (choice == null) return [];

        var events = new List<ModelStreamEvent>();

        ReadReasoning(choice["delta"]);
        ReadText(choice["delta"], events);
        ReadToolCallFragments(choice["delta"]?["tool_calls"]);

        var finish = choice["finish_reason"]?.GetValue<string>();

        if (finish != null) Finish(finish, events);

        return events;
    }

    private void ReadReasoning(JsonNode delta)
    {
        var reasoning = delta?[OpenAiChatModelClient.ReasoningField]?.GetValue<string>();

        if (string.IsNullOrEmpty(reasoning)) return;

        ModelStreamLimits.EnsureAnswerTextFits(_text.Length + _reasoning.Length, reasoning.Length);

        _reasoning.Append(reasoning);
    }

    private void ReadText(JsonNode delta, List<ModelStreamEvent> events)
    {
        var content = delta?["content"]?.GetValue<string>();

        if (string.IsNullOrEmpty(content)) return;

        ModelStreamLimits.EnsureAnswerTextFits(_text.Length + _reasoning.Length, content.Length);

        _text.Append(content);
        events.Add(new ModelTextDelta(content));
    }

    private void ReadToolCallFragments(JsonNode fragments)
    {
        if (fragments is not JsonArray array) return;

        foreach (var fragment in array)
        {
            var slot = ResolveSlot(fragment);

            if (!_calls.TryGetValue(slot, out var call)) _calls[slot] = call = StartCall();

            call.Id ??= fragment["id"]?.GetValue<string>();

            var function = fragment["function"];

            if (!string.IsNullOrEmpty(function?["name"]?.GetValue<string>())) call.Name = function["name"].GetValue<string>();

            var arguments = function?["arguments"]?.GetValue<string>();

            ModelStreamLimits.EnsureToolArgumentsFit(call.Arguments.Length, arguments?.Length ?? 0);

            call.Arguments.Append(arguments);
        }
    }

    private PendingCall StartCall()
    {
        ModelStreamLimits.EnsureAnotherToolCallFits(_calls.Count + _completed.Count);

        return new PendingCall();
    }

    // Servers that send no "index" (some gateways, Gemini's compatibility layer) are told apart by id: a new id is a new call in the next free slot, a
    // repeated id is the same call, and a fragment with neither continues the most recent call. Never fall back to one shared slot: that would merge parallel calls.
    private int ResolveSlot(JsonNode fragment)
    {
        var index = fragment["index"]?.GetValue<int>();
        var id = fragment["id"]?.GetValue<string>();

        if (index != null) return Remember(index.Value);

        if (string.IsNullOrEmpty(id)) return Remember(_lastSlot ?? 0);

        var existing = _calls.Where(c => c.Value.Id == id).Select(c => (int?)c.Key).FirstOrDefault();

        return Remember(existing ?? (_calls.Count == 0 ? 0 : _calls.Keys.Max() + 1));
    }

    private int Remember(int slot)
    {
        _lastSlot = slot;

        return slot;
    }

    private void Finish(string finish, List<ModelStreamEvent> events)
    {
        _finishReason = finish;

        foreach (var (index, pending) in _calls)
        {
            var call = pending.Complete(index);

            _completed.Add(call);
            events.Add(new ModelToolCallCompleted(call));
        }

        _calls.Clear();
        _lastSlot = null;
    }

    private ModelStopReason MapStopReason() => _completed.Count > 0 ? ModelStopReason.ToolUse : _finishReason switch
    {
        "stop" => ModelStopReason.EndTurn,
        "tool_calls" => ModelStopReason.ToolUse,
        "length" => ModelStopReason.MaxTokens,
        _ => ModelStopReason.Other
    };

    private sealed class PendingCall
    {
        public string Id { get; set; }

        public string Name { get; set; }

        public StringBuilder Arguments { get; } = new();

        public ModelToolCall Complete(int index)
        {
            if (string.IsNullOrEmpty(Name)) throw new ModelResponseInvalidException("a tool call has no name");

            return ModelToolArguments.ToCall(string.IsNullOrEmpty(Id) ? $"call_{index}" : Id, Name, Arguments.ToString());
        }
    }
}
