using System.Text.Json;
using Squid.Api.Assistant.Runs.Exceptions;
using Squid.Api.Mcp;
using Squid.Core.Services.Assistant.Runs;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant.Runs;

public sealed partial class AssistantRunExecution
{
    // ── Waiting ─────────────────────────────────────────────────────────────

    // An apply the server refused for want of a person's approval, which this very run asked for and which still waits, makes the run stop and wait (the model is not left to retry or to ask the person in its own words). The
    // placeholder it is given is saved in the turn and replaced by the real result once the person has decided.
    private async Task<AssistantToolResult> WaitForApprovalIfAskedAsync(ModelToolCall call, AssistantToolResult result)
    {
        var planId = AssistantApprovalWait.RefusedPlanId(call.Name, result);

        if (planId == null) return result;

        var approval = await approvals.GetAsync(planId, _ctx.Owner.UserId, _ctx.Token);

        if (!AssistantApprovalWait.IsWaitedOnBy(approval, _ctx.Claim.RunId)) return result;

        _ctx.Awaiting = new AwaitingApproval(planId, call.Id, call.ArgumentsJson, approval.ExpiresAt);
        _ctx.AwaitedConfirmation = approval.Confirmation;

        return new AssistantToolResult(AssistantApprovalWait.WaitingText(planId), false, null);
    }

    private static ModelMessage SkippedWhileWaiting(ModelToolCall call) => ModelMessage.FromToolResult(call.Id, AssistantApprovalWait.SkippedText(), true);

    // The turn so far, the awaiting state and the events in one fenced write; the run then ends here for this worker, which gives up its heartbeat first so nothing renews a lease the pause releases.
    private async Task PauseIfWaitingAsync(int turn, List<ModelMessage> messages, ModelUsage usage)
    {
        if (_ctx.Awaiting == null) return;

        _ctx.Heartbeat.Cancel();

        var events = new List<RunEvent> { Event(AssistantEventKinds.TurnCompleted, new { turn }), new(AssistantEventKinds.ApprovalRequested, AssistantApprovalWait.RequestedPayload(_ctx.Awaiting, _ctx.AwaitedConfirmation)) };

        Held(await runs.PauseAsync(_ctx.Claim.RunId, _ctx.Claim.Attempt, new RunPause(messages, usage, _ctx.Awaiting, events), _ctx.Token));

        throw new AssistantRunAwaitingApprovalException(_ctx.Awaiting.PlanId);
    }

    // ── Resuming ────────────────────────────────────────────────────────────

    // A run claimed with something it waited for settles that first: the outcome → told → the apply, or why there is none → its result replaces the placeholder. A crash anywhere in it is taken over and settled again: the
    // apply is the plan's own (approval consumed, token resumed, completed operations replayed from their idempotency records), so the change happens once however many times it is asked.
    private async Task ResolveAwaitedApprovalAsync()
    {
        if (_ctx.Claim.Awaiting == null) return;

        var outcome = await ReadOutcomeAsync();

        Held(await runs.AppendEventsAsync(_ctx.Claim.RunId, _ctx.Claim.Attempt, [new RunEvent(AssistantEventKinds.ApprovalDecided, AssistantApprovalWait.DecidedPayload(_ctx.Claim.Awaiting.PlanId, outcome))], _ctx.Token));

        var result = await ApplyOrExplainAsync(outcome);

        await ReplaceWaitingAsync(outcome, result);
    }

    private async Task<AssistantApprovalOutcome> ReadOutcomeAsync()
    {
        var approval = await approvals.GetAsync(_ctx.Claim.Awaiting.PlanId, _ctx.Owner.UserId, _ctx.Token);

        return AssistantApprovalWait.OutcomeOf(approval?.Status);
    }

    private async Task<AssistantToolResult> ApplyOrExplainAsync(AssistantApprovalOutcome outcome)
    {
        var awaiting = _ctx.Claim.Awaiting;

        if (outcome != AssistantApprovalOutcome.Approved) return new AssistantToolResult(AssistantApprovalWait.NotAppliedText(outcome), false, null);

        return await RunToolAsync(new ModelToolCall(awaiting.ToolCallId, McpTools.ApplyPlan, awaiting.ArgumentsJson));
    }

    private async Task ReplaceWaitingAsync(AssistantApprovalOutcome outcome, AssistantToolResult result)
    {
        var awaiting = _ctx.Claim.Awaiting;
        var text = AssistantToolResultLimits.Cap(result.Text);
        var replacement = ModelMessage.FromToolResult(awaiting.ToolCallId, text, result.IsError);
        var finished = Event(AssistantEventKinds.ToolFinished, new { id = awaiting.ToolCallId, name = McpTools.ApplyPlan, isError = result.IsError, preview = AssistantToolResultLimits.Preview(text) });

        Held(await runs.ResolveAwaitedAsync(_ctx.Claim.RunId, _ctx.Claim.Attempt, new RunResolution(replacement, [finished]) { NextInput = NextInputFor(outcome, awaiting.PlanId, text) }, _ctx.Token));

        ReplaceInMemory(replacement);
    }

    // A run of a person's own computer is put back in the queue by the very write that settles it, with the outcome as what its next attempt is asked; one the server's own worker goes on with needs none.
    private string NextInputFor(AssistantApprovalOutcome outcome, string planId, string resultText) => _ctx.Owner.IsLocal ? AssistantApprovalWait.RunnerInput(outcome, planId, resultText) : null;

    // The conversation the model sees is the one the store now holds: the newest tool message of that call id is the placeholder.
    private void ReplaceInMemory(ModelMessage replacement)
    {
        var index = _ctx.Messages.FindLastIndex(m => m.Role == Squid.Message.Enums.Assistant.ModelRole.ToolResult && m.ToolCallId == replacement.ToolCallId);

        if (index >= 0) _ctx.Messages[index] = replacement;
    }

    private static RunEvent Event(string kind, object payload) => new(kind, JsonSerializer.Serialize(payload));
}
