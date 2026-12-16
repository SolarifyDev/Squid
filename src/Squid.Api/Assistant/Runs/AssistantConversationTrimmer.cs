using System.Text;
using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant.Runs;

/// <summary>
/// Keeps the conversation sent to a model within a budget of estimated tokens, without touching what is saved. In order: shorten tool results, oldest first, to a short head with a marker; drop the oldest
/// whole turns (a turn is a user message and everything the assistant did to answer it); and only when nothing but the newest turn is left, shorten ITS tool results further (a smaller head, then none).
/// A turn is never cut in the middle, so a tool call is never separated from its result, and the newest turn is never dropped. The budget is always met except by what cannot shrink: the newest turn's own
/// text and tool calls. Every step walks the messages once with a running total, so the cost is linear in the conversation, and each step honours cancellation.
/// </summary>
public static class AssistantConversationTrimmer
{
    /// <summary>English averages about 4 characters to a token.</summary>
    public const int AsciiCharsPerToken = 4;

    /// <summary>Characters outside ASCII (Chinese, Japanese, Korean, most others) are closer to one token each, so they are counted one each: the estimate comes from the characters, not from a flat ratio.</summary>
    public const int TokensPerNonAsciiChar = 1;

    /// <summary>What the role and framing of one message cost.</summary>
    public const int MessageOverheadTokens = 4;

    /// <summary>The estimate is rough, so this share of the context window is left unused.</summary>
    public const int SafetyMarginPercent = 10;

    /// <summary>The room kept for the answer when no output limit is set (a format that requires one sends 16000).</summary>
    public const int DefaultAnswerReserveTokens = 16_000;

    public const int MinBudgetTokens = 1_000;

    public const int ShortenedToolResultChars = 500;

    public const int NewestTurnToolResultChars = 100;

    public static int EstimateTokens(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        var span = text.AsSpan();

        if (Ascii.IsValid(span)) return (span.Length + AsciiCharsPerToken - 1) / AsciiCharsPerToken;

        var ascii = 0;

        foreach (var c in span) ascii += c < 128 ? 1 : 0;

        return (ascii + AsciiCharsPerToken - 1) / AsciiCharsPerToken + (span.Length - ascii) * TokensPerNonAsciiChar;
    }

    /// <summary>The tokens the conversation may use: the context window (less the safety margin), minus the room for the answer and what every call carries besides the conversation (the system prompt and the tool definitions).</summary>
    public static int BudgetTokensFor(AssistantRunLimits limits, int fixedTokens)
    {
        var usable = (long)limits.ContextWindowTokens * (100 - SafetyMarginPercent) / 100;
        var answer = Math.Min(limits.MaxOutputTokens ?? DefaultAnswerReserveTokens, limits.ContextWindowTokens / 2);

        return (int)Math.Max(MinBudgetTokens, usable - answer - fixedTokens);
    }

    public static IReadOnlyList<ModelMessage> Trim(IReadOnlyList<ModelMessage> messages, int budgetTokens, CancellationToken ct)
    {
        var sizes = Measure(messages, ct, out var total);

        if (total <= budgetTokens) return messages;

        var kept = messages.ToArray();
        var first = 0;

        Shorten(kept, sizes, ref total, 0, ShortenedToolResultChars, budgetTokens, ct);
        DropOldestTurns(kept, sizes, ref total, ref first, budgetTokens, ct);
        Shorten(kept, sizes, ref total, first, NewestTurnToolResultChars, budgetTokens, ct);
        Shorten(kept, sizes, ref total, first, 0, budgetTokens, ct);

        return kept[first..];
    }

    public static int Size(IEnumerable<ModelMessage> messages) => messages.Sum(Size);

    public static int Size(ModelMessage message) => MessageOverheadTokens + EstimateTokens(message.Text) + message.ToolCalls.Sum(c => EstimateTokens(c.Name) + EstimateTokens(c.ArgumentsJson));

    private static int[] Measure(IReadOnlyList<ModelMessage> messages, CancellationToken ct, out long total)
    {
        var sizes = new int[messages.Count];

        total = 0;

        for (var i = 0; i < sizes.Length; i++)
        {
            ct.ThrowIfCancellationRequested();

            sizes[i] = Size(messages[i]);
            total += sizes[i];
        }

        return sizes;
    }

    // One pass, oldest first, from message `from`: a tool result longer than `headChars` (and than its shortened form) is cut to that head and a marker, until the total fits.
    private static void Shorten(ModelMessage[] kept, int[] sizes, ref long total, int from, int headChars, int budgetTokens, CancellationToken ct)
    {
        for (var i = from; i < kept.Length && total > budgetTokens; i++)
        {
            ct.ThrowIfCancellationRequested();

            if (kept[i].Role != ModelRole.ToolResult || kept[i].Text is not { } text || text.Length <= headChars) continue;

            var shortened = kept[i] with { Text = ShortenedText(text, headChars) };

            if (shortened.Text.Length >= text.Length) continue;

            var size = Size(shortened);

            total += size - sizes[i];
            sizes[i] = size;
            kept[i] = shortened;
        }
    }

    private static string ShortenedText(string text, int headChars)
    {
        var removed = text.Length - headChars;

        return headChars == 0 ? $"[removed to fit the conversation: {removed} characters]" : new StringBuilder(text, 0, headChars, headChars + 100).Append($"\n[shortened to fit the conversation: {removed} more characters removed]").ToString();
    }

    // Drops whole oldest turns, one running total, until the total fits or only the newest turn is left (which is never dropped).
    private static void DropOldestTurns(ModelMessage[] kept, int[] sizes, ref long total, ref int first, int budgetTokens, CancellationToken ct)
    {
        while (total > budgetTokens && NextTurnStart(kept, first) is var next and > 0)
        {
            ct.ThrowIfCancellationRequested();

            for (var i = first; i < next; i++) total -= sizes[i];

            first = next;
        }
    }

    // The index where the turn after the one starting at `first` begins; 0 when there is none.
    private static int NextTurnStart(ModelMessage[] kept, int first)
    {
        for (var i = first + 1; i < kept.Length; i++)
        {
            if (kept[i].Role == ModelRole.User) return i;
        }

        return 0;
    }
}
