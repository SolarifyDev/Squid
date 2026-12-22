using Squid.Message.Attributes;
using Squid.Message.Enums.Assistant;

namespace Squid.Message.Models.Assistant;

/// <summary>
/// One call a model asked for. <see cref="ArgumentsJson"/> is the complete JSON object text of the arguments, always parseable: when what the model wrote was not a JSON object it is <c>{}</c> and
/// <see cref="ArgumentsError"/> says why, so the run answers the call with that error instead of running the tool.
/// </summary>
public sealed record ModelToolCall(string Id, string Name, string ArgumentsJson)
{
    /// <summary>Null for a call whose arguments were valid. Otherwise the text of the tool error the model is given for this call.</summary>
    public string ArgumentsError { get; init; }
}

/// <summary>
/// What a provider needs back, beyond the text and tool calls, to continue the answer it gave: the thinking blocks and signatures of Anthropic, the <c>reasoning_content</c> of DeepSeek. Opaque to everything but the format
/// that wrote it: <see cref="Format"/> is that format's kind and <see cref="Model"/> the model it came from, and only that format sends it back, and only to that model. It is never shown to a person, logged or given to a tool.
/// </summary>
public sealed record ModelProviderState(string Format, string Model, [property: NotLogged] string Data);

/// <summary>A tool offered to the model; <see cref="InputSchemaJson"/> is a JSON Schema object (<c>{"type":"object",...}</c>).</summary>
public sealed record ModelToolDefinition(string Name, string Description, string InputSchemaJson);

/// <summary>
/// One message of the conversation sent to a model, neutral across wire formats. A <see cref="ModelRole.User"/> message has <see cref="Text"/>; an
/// <see cref="ModelRole.Assistant"/> message has <see cref="Text"/> and/or <see cref="ToolCalls"/>; a <see cref="ModelRole.ToolResult"/> message answers
/// the call <see cref="ToolCallId"/> with <see cref="Text"/> (and <see cref="IsError"/> when the tool failed).
/// </summary>
public sealed record ModelMessage
{
    public ModelRole Role { get; init; }

    public string Text { get; init; }

    public IReadOnlyList<ModelToolCall> ToolCalls { get; init; } = [];

    public string ToolCallId { get; init; }

    public bool IsError { get; init; }

    /// <summary>Null for every message that carries none, and for every message stored before this existed.</summary>
    [NotLogged]
    public ModelProviderState ProviderState { get; init; }

    /// <summary>An assistant message with neither text nor tool calls: a provider refuses it on the next request (<c>content: []</c>, or a null content without calls), so it is never saved and never sent.</summary>
    public bool IsEmptyAssistant => Role == ModelRole.Assistant && string.IsNullOrEmpty(Text) && ToolCalls.Count == 0;

    public static ModelMessage FromUser(string text) => new() { Role = ModelRole.User, Text = text };

    public static ModelMessage FromAssistant(string text, IReadOnlyList<ModelToolCall> toolCalls = null, ModelProviderState providerState = null) => new() { Role = ModelRole.Assistant, Text = text, ToolCalls = toolCalls ?? [], ProviderState = providerState };

    public static ModelMessage FromToolResult(string toolCallId, string text, bool isError = false) => new() { Role = ModelRole.ToolResult, ToolCallId = toolCallId, Text = text, IsError = isError };
}

public sealed record ModelRequest
{
    public string SystemPrompt { get; init; }

    public IReadOnlyList<ModelMessage> Messages { get; init; } = [];

    public IReadOnlyList<ModelToolDefinition> Tools { get; init; } = [];

    public int MaxOutputTokens { get; init; }
}
