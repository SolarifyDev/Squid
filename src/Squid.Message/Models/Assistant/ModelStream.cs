using Squid.Message.Enums.Assistant;

namespace Squid.Message.Models.Assistant;

public sealed record ModelUsage(int InputTokens, int OutputTokens);

/// <summary>What a model client yields while a turn streams: text deltas, each tool call as it completes, then exactly one <see cref="ModelFinished"/>.</summary>
public abstract record ModelStreamEvent;

public sealed record ModelTextDelta(string Text) : ModelStreamEvent;

/// <summary>A tool call whose arguments are complete (fragments already assembled into one JSON object text).</summary>
public sealed record ModelToolCallCompleted(ModelToolCall Call) : ModelStreamEvent;

/// <summary>The end of the turn: the whole assistant message (text and tool calls), why it stopped and what it cost.</summary>
public sealed record ModelFinished(ModelMessage Message, ModelStopReason StopReason, ModelUsage Usage) : ModelStreamEvent;
