using Squid.Core.Services.Assistant.Models.Exceptions;

namespace Squid.Core.Services.Assistant.Models;

/// <summary>
/// What a streamed answer may not exceed. A run has no time limit, so a hostile or broken endpoint is bounded by size instead: every wire format reads through these, and a breach is
/// <see cref="ModelResponseInvalidException"/>, raised as soon as it is seen and before more is kept.
/// </summary>
public static class ModelStreamLimits
{
    /// <summary>One line of the event stream, in characters.</summary>
    public const int MaxSseLineChars = 4 * 1024 * 1024;

    /// <summary>The data of one event (its lines together), in characters.</summary>
    public const int MaxSseEventChars = 4 * 1024 * 1024;

    /// <summary>The text of one answer, in characters.</summary>
    public const int MaxAnswerTextChars = 2 * 1024 * 1024;

    /// <summary>The arguments of one tool call, in characters.</summary>
    public const int MaxToolArgumentsChars = 1024 * 1024;

    /// <summary>The tool calls of one turn.</summary>
    public const int MaxToolCallsPerTurn = 64;

    /// <summary>Everything one response may carry in total, in bytes, whatever its events: an endpoint that streams endless small events never reaches the limits of one event, line or answer.</summary>
    public const long MaxResponseBytes = 64L * 1024 * 1024;

    public static void EnsureResponseFits(long readBytes, long maxBytes = MaxResponseBytes)
    {
        if (readBytes > maxBytes)
            throw new ModelResponseInvalidException($"the response is longer than {maxBytes / (1024 * 1024)} MB");
    }

    public static void EnsureAnswerTextFits(int keptChars, int addedChars)
    {
        if (keptChars + (long)addedChars > MaxAnswerTextChars)
            throw new ModelResponseInvalidException($"the answer's text is longer than {MaxAnswerTextChars / (1024 * 1024)} MB");
    }

    public static void EnsureToolArgumentsFit(int keptChars, int addedChars)
    {
        if (keptChars + (long)addedChars > MaxToolArgumentsChars)
            throw new ModelResponseInvalidException($"the arguments of a tool call are longer than {MaxToolArgumentsChars / (1024 * 1024)} MB");
    }

    /// <summary>Call before taking a new tool call into the turn; <paramref name="callsSoFar"/> is how many it already holds.</summary>
    public static void EnsureAnotherToolCallFits(int callsSoFar)
    {
        if (callsSoFar >= MaxToolCallsPerTurn)
            throw new ModelResponseInvalidException($"the answer holds more than {MaxToolCallsPerTurn} tool calls");
    }
}
