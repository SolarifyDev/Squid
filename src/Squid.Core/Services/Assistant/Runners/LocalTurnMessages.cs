using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Runners;

/// <summary>
/// A local attempt's turn as a conversation stores it, in the order it happened: the text before a call, the call (calls made with no text between them are one assistant message), what each answered, then the next text, and the text after the last call. The
/// order comes from the server's own record: each call carries the last text sequence number the runner had sent when it was made, and the runner sends its text before it lets a tool run.
/// </summary>
public static class LocalTurnMessages
{
    public const string UnfinishedToolText = "The call did not finish: the assistant stopped before the tool answered.";

    /// <param name="waitingText">What the answer of the call that waits for a person is stored as until they decide (the run is then settled and the real result replaces it); null stores each call's own result.</param>
    public static List<ModelMessage> Build(LocalTurn turn, string waitingToolCallId = null, string waitingText = null)
    {
        var messages = new List<ModelMessage>();
        var pieces = turn.Pieces.OrderBy(p => p.Seq).ToList();
        var used = 0;

        foreach (var group in InGroups(turn.ToolCalls))
        {
            var text = string.Concat(pieces.Skip(used).TakeWhile(p => p.Seq <= group[0].TextSeq).Select(p => p.Text));

            used += pieces.Skip(used).TakeWhile(p => p.Seq <= group[0].TextSeq).Count();

            messages.Add(ModelMessage.FromAssistant(string.IsNullOrEmpty(text) ? null : text, group.Select(c => new ModelToolCall(c.ToolCallId, c.Name, c.ArgumentsJson)).ToList()));
            messages.AddRange(group.Select(c => ResultOf(c, waitingToolCallId, waitingText)));
        }

        var rest = string.Concat(pieces.Skip(used).Select(p => p.Text));

        if (!string.IsNullOrEmpty(rest)) messages.Add(ModelMessage.FromAssistant(rest));

        return messages;
    }

    private static List<List<LocalToolCall>> InGroups(IReadOnlyList<LocalToolCall> calls)
    {
        var groups = new List<List<LocalToolCall>>();

        foreach (var call in calls)
        {
            if (groups.Count > 0 && groups[^1][0].TextSeq == call.TextSeq) groups[^1].Add(call);
            else groups.Add([call]);
        }

        return groups;
    }

    private static ModelMessage ResultOf(LocalToolCall call, string waitingToolCallId, string waitingText)
    {
        if (waitingToolCallId != null && call.ToolCallId == waitingToolCallId) return ModelMessage.FromToolResult(call.ToolCallId, waitingText);

        return call.ResultText == null ? ModelMessage.FromToolResult(call.ToolCallId, UnfinishedToolText, true) : ModelMessage.FromToolResult(call.ToolCallId, call.ResultText, call.IsError);
    }
}
