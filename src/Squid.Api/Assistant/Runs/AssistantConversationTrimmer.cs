using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant.Runs;

/// <summary>
/// Keeps the conversation sent to a model within a budget, without touching what is saved. Two steps, in order: shorten tool results, oldest first, to a short head with a marker; then drop
/// the oldest whole turns (a turn is a user message and everything the assistant did to answer it). A turn is never cut in the middle, so a tool call is never separated from its result, and
/// the newest turn is never dropped. Sizes are characters, a model's tokens being about <see cref="CharsPerToken"/> of them.
/// </summary>
public static class AssistantConversationTrimmer
{
    public const int CharsPerToken = 4;

    /// <summary>The conversation may use this many times the answer limit of one turn: the settings carry no context window, and the answer limit is the one size an operator has set.</summary>
    public const int TokensPerOutputToken = 16;

    public const int ShortenedToolResultChars = 500;

    public static int BudgetCharsFor(AssistantModelLimits limits) => limits.MaxOutputTokensPerTurn * TokensPerOutputToken * CharsPerToken;

    public static IReadOnlyList<ModelMessage> Trim(IReadOnlyList<ModelMessage> messages, int budgetChars)
    {
        if (Size(messages) <= budgetChars) return messages;

        var kept = messages.ToList();

        ShortenToolResults(kept, budgetChars);
        DropOldestTurns(kept, budgetChars);

        return kept;
    }

    public static int Size(IEnumerable<ModelMessage> messages) => messages.Sum(Size);

    public static int Size(ModelMessage message) => (message.Text?.Length ?? 0) + message.ToolCalls.Sum(c => c.Name.Length + c.ArgumentsJson.Length);

    private static void ShortenToolResults(List<ModelMessage> kept, int budgetChars)
    {
        for (var i = 0; i < kept.Count && Size(kept) > budgetChars; i++)
        {
            if (kept[i].Role == ModelRole.ToolResult && kept[i].Text?.Length > ShortenedToolResultChars) kept[i] = Shorten(kept[i]);
        }
    }

    private static ModelMessage Shorten(ModelMessage result) => result with { Text = $"{result.Text[..ShortenedToolResultChars]}\n[shortened to fit the conversation: {result.Text.Length - ShortenedToolResultChars} more characters removed]" };

    private static void DropOldestTurns(List<ModelMessage> kept, int budgetChars)
    {
        while (Size(kept) > budgetChars && NextTurnStart(kept) is var next and > 0) kept.RemoveRange(0, next);
    }

    // The index where the second turn starts: everything before it is the oldest turn. 0 when there is only one turn, which is never dropped.
    private static int NextTurnStart(List<ModelMessage> kept)
    {
        for (var i = 1; i < kept.Count; i++)
        {
            if (kept[i].Role == ModelRole.User) return i;
        }

        return 0;
    }
}
