using Squid.Api.Assistant.Exceptions;
using Squid.Api.Assistant.Runs.Exceptions;
using Squid.Core.Services.Assistant.Identity.Exceptions;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant.Runs;

public sealed partial class AssistantRunExecution
{
    // Model calls until the model answers without asking for a tool. A turn's messages are saved only when the turn is complete, all at once, so a run taken over after a crash starts its unfinished
    // turn again from the saved conversation (the tools are read-only, so asking twice is harmless).
    private async Task RunTurnsAsync()
    {
        for (var turn = 1; turn <= _ctx.Limits.MaxSteps; turn++)
        {
            await EnsureStillAllowedAsync();

            var finished = await StreamTurnAsync();

            await EnsureAnswerNotCutOffAsync(turn, finished);

            var messages = await AnswerToolCallsAsync(finished);

            await PauseIfWaitingAsync(turn, messages, finished.Usage);

            await SaveTurnAsync(turn, messages, finished.Usage);

            if (finished.Message.ToolCalls.Count == 0) return;
        }

        throw new AssistantRunLimitReachedException($"{_ctx.Limits.MaxSteps} model calls");
    }

    // An answer cut off by the output limit is saved as far as it went (text only: a tool call cut off in the middle is not a call), and the run ends.
    private async Task EnsureAnswerNotCutOffAsync(int turn, ModelFinished finished)
    {
        if (finished.StopReason != ModelStopReason.MaxTokens) return;

        await SaveTurnAsync(turn, TextOnly(finished.Message), finished.Usage);

        throw new AssistantRunLimitReachedException(_ctx.Limits.MaxOutputTokens is { } tokens ? $"{tokens} output tokens for one answer" : "the output length the model allows for one answer");
    }

    private async Task<List<ModelMessage>> AnswerToolCallsAsync(ModelFinished finished)
    {
        var messages = new List<ModelMessage>();

        if (!finished.Message.IsEmptyAssistant) messages.Add(finished.Message);

        foreach (var call in finished.Message.ToolCalls) messages.Add(_ctx.Awaiting == null ? await ExecuteToolAsync(call) : SkippedWhileWaiting(call));

        return messages;
    }

    private async Task<ModelFinished> StreamTurnAsync()
    {
        ModelFinished finished = null;

        _ctx.LastFlush = DateTime.MinValue;

        await foreach (var ev in _ctx.Client.StreamAsync(_ctx.Connection, BuildRequest(), _ctx.Token))
        {
            if (ev is ModelTextDelta delta) await BufferTextAsync(delta.Text);

            if (ev is ModelFinished done) finished = done;
        }

        await FlushTextAsync();

        return finished ?? throw new ModelResponseInvalidException("the stream ended without a final event");
    }

    private ModelRequest BuildRequest() => new()
    {
        SystemPrompt = _ctx.SystemPrompt,
        Messages = AssistantConversationTrimmer.Trim(_ctx.Messages, AssistantConversationTrimmer.BudgetTokensFor(_ctx.Limits, _ctx.FixedTokens), _ctx.Token),
        Tools = _ctx.Tools,
        MaxOutputTokens = _ctx.Limits.MaxOutputTokens ?? 0
    };

    private static List<ModelMessage> TextOnly(ModelMessage message) => string.IsNullOrEmpty(message.Text) ? [] : [ModelMessage.FromAssistant(message.Text)];

    private async Task SaveTurnAsync(int turn, List<ModelMessage> messages, ModelUsage usage)
    {
        Held(await runs.AppendTurnAsync(_ctx.Claim.RunId, _ctx.Claim.Attempt, messages, usage, _ctx.Token));

        _ctx.Messages.AddRange(messages);

        await EmitAsync(AssistantEventKinds.TurnCompleted, new { turn });
    }

    // ── Tools ───────────────────────────────────────────────────────────────

    private async Task<ModelMessage> ExecuteToolAsync(ModelToolCall call)
    {
        await EmitAsync(AssistantEventKinds.ToolStarted, new { id = call.Id, name = call.Name });

        var result = await WaitForApprovalIfAskedAsync(call, await RunToolAsync(call));

        if (_ctx.Awaiting?.ToolCallId == call.Id) return ModelMessage.FromToolResult(call.Id, result.Text);

        var text = AssistantToolResultLimits.Cap(result.Text);

        await EmitAsync(AssistantEventKinds.ToolFinished, new { id = call.Id, name = call.Name, isError = result.IsError, preview = AssistantToolResultLimits.Preview(text) });

        return ModelMessage.FromToolResult(call.Id, text, result.IsError);
    }

    // A tool the model named wrongly, or with arguments that do not parse, is an error the model is told about and can correct; a tool it may not run, or a user it may not act as, ends the run.
    private async Task<AssistantToolResult> RunToolAsync(ModelToolCall call)
    {
        if (call.ArgumentsError != null) return new AssistantToolResult(call.ArgumentsError, true, null);

        try
        {
            return await tools.ExecuteAsync(new AssistantToolCall(_ctx.Owner.UserId, _ctx.Owner.SpaceId, call.Name, call.ArgumentsJson) { RunId = _ctx.Claim.RunId }, _ctx.Token);
        }
        catch (Exception ex) when (ex is AssistantToolUnknownException or AssistantToolArgumentsInvalidException)
        {
            return new AssistantToolResult(ex.Message, true, null);
        }
        catch (Exception ex) when (ex is AssistantToolNotAllowedException or AssistantSpaceIdInvalidException or AssistantUserDisabledException or AssistantUserNotAPersonException or AssistantUserNotFoundException or AssistantUserIdInvalidException)
        {
            throw new AssistantRunToolRefusedException(call.Name);
        }
    }
}
