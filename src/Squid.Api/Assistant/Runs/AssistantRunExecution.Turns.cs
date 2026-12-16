using Squid.Api.Assistant.Exceptions;
using Squid.Api.Assistant.Runs.Exceptions;
using Squid.Core.Services.Assistant.Identity.Exceptions;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Assistant.Runs;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant.Runs;

public sealed partial class AssistantRunExecution
{
    // Model calls until the model answers without asking for a tool. A turn's messages are saved only when the turn is complete, all at once, so a run taken over after a crash starts its unfinished
    // turn again from the saved conversation (the tools are read-only, so asking twice is harmless). An answer the output limit cut off is carried and continued (below): it is still one turn.
    private async Task RunTurnsAsync()
    {
        for (var turn = 1; turn <= _ctx.Limits.MaxSteps; turn++)
        {
            await EnsureStillAllowedAsync();

            var finished = await StreamTurnAsync();

            if (await CarryCutOffAnswerAsync(turn, finished)) continue;

            finished = WithCarried(finished);

            var messages = await AnswerToolCallsAsync(finished);

            await PauseIfWaitingAsync(turn, messages, finished.Usage);

            await SaveTurnAsync(turn, messages, finished.Usage);

            _ctx.ClearCarry();

            if (finished.Message.ToolCalls.Count == 0) return;
        }

        await SaveCarriedTextAsync(_ctx.Limits.MaxSteps);

        throw new AssistantRunLimitReachedException($"{_ctx.Limits.MaxSteps} model calls");
    }

    private async Task SaveCarriedTextAsync(int turn)
    {
        if (_ctx.CarryUsage != null) await SaveTurnAsync(turn, TextOnly(ModelMessage.FromAssistant(_ctx.Carry.ToString())), _ctx.CarryUsage);
    }

    // An answer cut off by the output limit is not saved yet: its text is carried, the model is asked to continue (a request-only user message, never stored as something the person wrote), and what comes is added to it, so
    // the person sees one answer and one message is saved. Its tool calls, whole or cut in the middle, are dropped and never run: the model makes them again if it still needs them. Two cut-offs in a row that
    // add no text end the run, with the text so far saved.
    private async Task<bool> CarryCutOffAnswerAsync(int turn, ModelFinished finished)
    {
        if (finished.StopReason != ModelStopReason.MaxTokens) return false;

        var added = finished.Message.Text ?? string.Empty;

        _ctx.Carry.Append(added);
        _ctx.CarryUsage = Add(_ctx.CarryUsage, finished.Usage);
        _ctx.FruitlessContinuations = added.Length == 0 ? _ctx.FruitlessContinuations + 1 : 0;

        if (_ctx.FruitlessContinuations >= AssistantContinuation.MaxFruitless) await SaveCarriedAndEndAsync(turn);

        _ctx.Continuing = true;

        return true;
    }

    private async Task SaveCarriedAndEndAsync(int turn)
    {
        await SaveCarriedTextAsync(turn);

        throw new AssistantRunLimitReachedException(_ctx.Limits.MaxOutputTokens is { } tokens ? $"{tokens} output tokens for one answer" : "the output length the model allows for one answer");
    }

    // The turn's answer with what was carried in front of its text, and what the carried calls cost added to its cost.
    private ModelFinished WithCarried(ModelFinished finished)
    {
        if (_ctx.Carry.Length == 0 && _ctx.CarryUsage == null) return finished;

        var text = _ctx.Carry + (finished.Message.Text ?? string.Empty);

        _ctx.Continuing = false;

        return finished with { Message = finished.Message with { Text = text.Length == 0 ? null : text }, Usage = Add(_ctx.CarryUsage, finished.Usage) };
    }

    private static ModelUsage Add(ModelUsage carried, ModelUsage usage) => carried == null ? usage : new ModelUsage(carried.InputTokens + usage.InputTokens, carried.OutputTokens + usage.OutputTokens);

    private async Task<List<ModelMessage>> AnswerToolCallsAsync(ModelFinished finished)
    {
        var messages = new List<ModelMessage>();

        if (!finished.Message.IsEmptyAssistant) messages.Add(finished.Message);

        foreach (var call in finished.Message.ToolCalls) messages.Add(_ctx.Awaiting == null ? await ExecuteToolAsync(call) : SkippedWhileWaiting(call));

        return messages;
    }

    // One model call, tried again for what a moment later may fix (AssistantModelRetry). A turn's tools run only after its stream is complete, so nothing a failed stream held was ever executed: a retry cannot run a tool twice.
    private async Task<ModelFinished> StreamTurnAsync()
    {
        for (var retry = 1; ; retry++)
        {
            try
            {
                return await StreamOnceAsync();
            }
            catch (Exception ex) when (AssistantModelRetry.CanRetry(ex, retry, _ctx.Token))
            {
                await BackOffAsync(ex, retry);
            }
        }
    }

    // Tells the client the call will be tried again (and, when it already showed text of it, that the turn starts over), then waits; cancelling the run ends the wait at once.
    private async Task BackOffAsync(Exception failure, int retry)
    {
        var wait = AssistantModelRetry.WaitFor(failure, retry, pacing.Jitter());
        var events = new List<RunEvent> { Event(AssistantEventKinds.ModelRetrying, new { attempt = retry, waitSeconds = Math.Round(wait.TotalSeconds, 1), reason = AssistantModelRetry.ReasonOf(failure) }) };

        if (_ctx.TextShown) events.Add(Event(AssistantEventKinds.RunResumed, new { attempt = _ctx.Claim.Attempt }));

        _ctx.PendingText.Clear();

        if (_ctx.TextShown && _ctx.Carry.Length > 0) events.Add(Event(AssistantEventKinds.TextDelta, new { text = _ctx.Carry.ToString() }));

        Held(await runs.AppendEventsAsync(_ctx.Claim.RunId, _ctx.Claim.Attempt, events, _ctx.Token));

        await pacing.DelayAsync(wait, _ctx.Token);
    }

    private async Task<ModelFinished> StreamOnceAsync()
    {
        ModelFinished finished = null;

        _ctx.LastFlush = DateTime.MinValue;
        _ctx.TextShown = false;
        _ctx.PendingText.Clear();

        await foreach (var ev in _ctx.Client.StreamAsync(_ctx.Connection, BuildRequest(), _ctx.Token))
        {
            if (ev is ModelTextDelta delta) await BufferTextAsync(delta.Text);

            if (ev is ModelFinished done) finished = done;
        }

        await FlushTextAsync();

        return finished ?? throw new ModelStreamEndedEarlyException();
    }

    private ModelRequest BuildRequest() => new()
    {
        SystemPrompt = _ctx.SystemPrompt,
        Messages = WithContinuation(AssistantConversationTrimmer.Trim(_ctx.Messages, AssistantConversationTrimmer.BudgetTokensFor(_ctx.Limits, _ctx.FixedTokens), _ctx.Token)),
        Tools = _ctx.Tools,
        MaxOutputTokens = _ctx.Limits.MaxOutputTokens ?? 0
    };

    // After a cut-off answer: what it said so far, then the request to go on. Both for this request only.
    private IReadOnlyList<ModelMessage> WithContinuation(IReadOnlyList<ModelMessage> trimmed)
    {
        if (!_ctx.Continuing) return trimmed;

        var messages = trimmed.ToList();

        if (_ctx.Carry.Length > 0) messages.Add(ModelMessage.FromAssistant(_ctx.Carry.ToString()));

        messages.Add(ModelMessage.FromUser(AssistantContinuation.Prompt));

        return messages;
    }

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
