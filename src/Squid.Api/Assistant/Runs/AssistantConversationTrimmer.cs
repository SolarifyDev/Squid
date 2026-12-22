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

    /// <summary>Once over budget the conversation is cut down to this share of it, so the next calls have room to grow before the next cut.</summary>
    public const int StepTargetPercent = 75;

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

        var cut = new StepCut(messages.ToArray(), sizes, budgetTokens, ct);

        cut.ReplayAppends();

        // What the steps could not shrink is the newest turn's own results: shortened further here, and only here, since it is the one place the cut has to be decided for the call at hand.
        Shorten(cut.Kept, cut.Sizes, ref cut.Running, cut.First, NewestTurnToolResultChars, budgetTokens, ct);
        Shorten(cut.Kept, cut.Sizes, ref cut.Running, cut.First, 0, budgetTokens, ct);

        return cut.Kept[cut.First..];
    }

    public static int Size(IEnumerable<ModelMessage> messages) => messages.Sum(Size);

    public static int Size(ModelMessage message) => MessageOverheadTokens + EstimateTokens(message.Text) + message.ToolCalls.Sum(c => EstimateTokens(c.Name) + EstimateTokens(c.ArgumentsJson)) + EstimateTokens(message.ProviderState?.Data);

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

    /// <summary>
    /// The conversation as it would have been cut had it been trimmed after every message that was ever appended. Appending message <c>i</c> that takes what is kept over the budget makes one step: the older tool results are
    /// shortened and then the oldest whole turns dropped until the rest is down to <see cref="StepTargetPercent"/> of the budget. Replaying that from the first message gives the same cut every time for the same messages, and the
    /// same start of the conversation for as long as nothing overflows, which is what a provider's prefix cache needs. Both the cut and the shortening only move forward, so the replay is linear.
    /// </summary>
    private sealed class StepCut(ModelMessage[] kept, int[] sizes, int budgetTokens, CancellationToken ct)
    {
        public readonly ModelMessage[] Kept = kept;
        public readonly int[] Sizes = sizes;
        public long Running;
        public int First;

        private int _shortenedUpTo;
        private int _turnStart;

        public void ReplayAppends()
        {
            for (var i = 0; i < Kept.Length; i++)
            {
                ct.ThrowIfCancellationRequested();

                if (Kept[i].Role == ModelRole.User) _turnStart = i;

                Running += Sizes[i];

                if (Running > budgetTokens) Step(i);
            }
        }

        private void Step(int last)
        {
            var target = (long)budgetTokens * StepTargetPercent / 100;

            ShortenOlderResults(last, target);
            DropOldestTurns(target);
        }

        // One pass over what is not yet shortened, oldest first: a result longer than the shortened form is cut to a head and a marker, until the total is down to the target.
        private void ShortenOlderResults(int last, long target)
        {
            _shortenedUpTo = Math.Max(_shortenedUpTo, First);

            for (; _shortenedUpTo <= last && Running > target; _shortenedUpTo++)
            {
                ct.ThrowIfCancellationRequested();

                var i = _shortenedUpTo;

                if (Kept[i].Role != ModelRole.ToolResult || Kept[i].Text is not { } text || text.Length <= ShortenedToolResultChars) continue;

                var shortened = Kept[i] with { Text = ShortenedText(text, ShortenedToolResultChars) };

                if (shortened.Text.Length >= text.Length) continue;

                var size = Size(shortened);

                Running += size - Sizes[i];
                Sizes[i] = size;
                Kept[i] = shortened;
            }
        }

        // Whole oldest turns, never the turn the appended message belongs to: a call is never separated from its result and the newest turn is never dropped.
        private void DropOldestTurns(long target)
        {
            while (Running > target && First < _turnStart)
            {
                ct.ThrowIfCancellationRequested();

                var next = First + 1;

                while (Kept[next].Role != ModelRole.User) next++;

                for (var i = First; i < next; i++) Running -= Sizes[i];

                First = next;
            }
        }
    }
}
