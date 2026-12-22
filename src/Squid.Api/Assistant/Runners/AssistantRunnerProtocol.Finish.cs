using Squid.Api.Assistant.Runs;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runs;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Assistant.Runners;
using Protocol = Squid.Message.Models.Assistant.Runners.AssistantRunnerProtocol;

namespace Squid.Api.Assistant.Runners;

public sealed partial class AssistantRunnerProtocolService
{
    private static readonly IReadOnlyDictionary<string, AssistantRunErrorKind> HarnessKinds = new Dictionary<string, AssistantRunErrorKind>(StringComparer.Ordinal)
    {
        [nameof(AssistantRunErrorKind.HarnessNotSignedIn)] = AssistantRunErrorKind.HarnessNotSignedIn,
        [nameof(AssistantRunErrorKind.HarnessCrashed)] = AssistantRunErrorKind.HarnessCrashed,
        [nameof(AssistantRunErrorKind.HarnessUnavailable)] = AssistantRunErrorKind.HarnessUnavailable,
        [nameof(AssistantRunErrorKind.HarnessLimitReached)] = AssistantRunErrorKind.HarnessLimitReached,
        [nameof(AssistantRunErrorKind.HarnessFailed)] = AssistantRunErrorKind.HarnessFailed
    };

    // ── Finish ──────────────────────────────────────────────────────────────

    // The attempt's end, flat: known outcome → the run is held by this attempt (else the answer is the one the first finish gave) → noted who answered → ended as the outcome says → what was reported is forgotten. Only the server's own record of the
    // harness's tool calls and the text it streamed becomes messages: nothing the runner claims about a tool, an approval or a deployment is read.
    public async Task<RunnerFinishDto> FinishAsync(AssistantRunnerIdentity runner, Guid runId, RunnerFinishBody body, CancellationToken ct)
    {
        EnsureOutcomeKnown(body);

        var state = await localRuns.FindRunAsync(runId, runner.RunnerId, ct).ConfigureAwait(false);

        if (state == null || state.Attempt != body.Attempt) return FinishedAs(Protocol.StateLost);

        if (!IsWorking(state)) return FinishedAs(AnswerOfFinished(state));

        await localRuns.RecordAnsweredByAsync(runId, AssistantRunnerHarnesses.Short(body.HarnessVersion), AssistantRunnerHarnesses.Short(body.Model), ct).ConfigureAwait(false);

        var status = await EndAsync(state, body, ct).ConfigureAwait(false);

        return FinishedAs(status);
    }

    private static void EnsureOutcomeKnown(RunnerFinishBody body)
    {
        if (body.Outcome is not (Protocol.OutcomeCompleted or Protocol.OutcomeCancelled or Protocol.OutcomeFailed))
            throw new FluentValidation.ValidationException($"outcome must be {Protocol.OutcomeCompleted}, {Protocol.OutcomeCancelled} or {Protocol.OutcomeFailed}");
    }

    private static bool IsWorking(LocalRunState state) => state.Status is nameof(AssistantRunStatus.Running) or nameof(AssistantRunStatus.Cancelling);

    // A repeated finish gets the answer the first one got: where the run is now. Put back in the queue after its approval was settled is still "waiting for an approval" to the attempt that asked.
    private static string AnswerOfFinished(LocalRunState state) => state.Status switch
    {
        nameof(AssistantRunStatus.Completed) or nameof(AssistantRunStatus.Failed) or nameof(AssistantRunStatus.Cancelled) => state.Status,
        nameof(AssistantRunStatus.AwaitingApproval) or nameof(AssistantRunStatus.Queued) => nameof(AssistantRunStatus.AwaitingApproval),
        _ => Protocol.StateLost
    };

    private static RunnerFinishDto FinishedAs(string status) => new() { Status = status };

    private async Task<string> EndAsync(LocalRunState state, RunnerFinishBody body, CancellationToken ct)
    {
        // A run a person stopped ends Cancelled whatever the harness says it did.
        if (state.Status == nameof(AssistantRunStatus.Cancelling) || body.Outcome == Protocol.OutcomeCancelled) return await FinishRunAsync(state, new RunOutcome(AssistantRunStatus.Cancelled) { SavesLocalTurn = true }, ct).ConfigureAwait(false);

        if (body.Outcome == Protocol.OutcomeFailed) return await FinishRunAsync(state, FailureOf(body), ct).ConfigureAwait(false);

        return await CompleteOrPauseAsync(state, body, ct).ConfigureAwait(false);
    }

    private async Task<string> FinishRunAsync(LocalRunState state, RunOutcome outcome, CancellationToken ct) => await runs.FinishAsync(state.RunId, state.Attempt, outcome, ct).ConfigureAwait(false) ? outcome.Status.ToString() : Protocol.StateLost;

    private async Task<string> CompleteOrPauseAsync(LocalRunState state, RunnerFinishBody body, CancellationToken ct)
    {
        var turn = await localRuns.LoadTurnAsync(state.RunId, state.Attempt, ct).ConfigureAwait(false);
        var waiting = turn.ToolCalls.FirstOrDefault(c => c.AwaitingPlanId != null);
        var approval = waiting == null ? null : await approvals.GetAsync(waiting.AwaitingPlanId, state.UserId, ct).ConfigureAwait(false);
        var messages = LocalTurnMessages.Build(turn, approval == null ? null : waiting?.ToolCallId, waiting == null ? null : AssistantApprovalWait.WaitingText(waiting.AwaitingPlanId));
        var usage = UsageOf(body);

        if (approval == null) return await CompleteAsync(state, messages, usage, ct).ConfigureAwait(false);

        return await PauseAsync(state, messages, usage, new AwaitingApproval(waiting.AwaitingPlanId, waiting.ToolCallId, waiting.ArgumentsJson, approval.ExpiresAt), approval, ct).ConfigureAwait(false);
    }

    private async Task<string> CompleteAsync(LocalRunState state, List<ModelMessage> messages, ModelUsage usage, CancellationToken ct)
    {
        var written = await runs.CompleteAsync(state.RunId, state.Attempt, new RunCompletion(messages, usage, [TurnCompleted()]) { ClearsLocalTurn = true }, ct).ConfigureAwait(false);

        return written ? nameof(AssistantRunStatus.Completed) : Protocol.StateLost;
    }

    // The run waits as a Builtin run does: the same store write, the same events. The decision, or the approval's expiry, then wakes the server's own worker, which applies the plan (or does not) and gives the run back to this computer.
    private async Task<string> PauseAsync(LocalRunState state, List<ModelMessage> messages, ModelUsage usage, AwaitingApproval awaiting, Squid.Message.Models.Plans.PlanApprovalDto approval, CancellationToken ct)
    {
        var events = new List<RunEvent> { TurnCompleted(), new(AssistantEventKinds.ApprovalRequested, AssistantApprovalWait.RequestedPayload(awaiting, approval.Confirmation)) };
        var written = await runs.PauseAsync(state.RunId, state.Attempt, new RunPause(messages, usage, awaiting, events) { ClearsLocalTurn = true }, ct).ConfigureAwait(false);

        return written ? nameof(AssistantRunStatus.AwaitingApproval) : Protocol.StateLost;
    }

    private static RunEvent TurnCompleted() => new(AssistantEventKinds.TurnCompleted, System.Text.Json.JsonSerializer.Serialize(new { turn = 1 }));

    private static ModelUsage UsageOf(RunnerFinishBody body) => new((int)Math.Clamp(body.Usage?.InputTokens ?? 0, 0, int.MaxValue), (int)Math.Clamp(body.Usage?.OutputTokens ?? 0, 0, int.MaxValue));

    // The kind is one of the harness's; the sentence is the server's own, and what the runner added is short and has no control characters.
    private static RunOutcome FailureOf(RunnerFinishBody body)
    {
        var kind = body.Error?.Kind != null && HarnessKinds.TryGetValue(body.Error.Kind, out var known) ? known : AssistantRunErrorKind.HarnessFailed;
        var detail = Detail(body.Error?.Message);

        return new RunOutcome(AssistantRunStatus.Failed, kind, detail == null ? SentenceOf(kind) : $"{SentenceOf(kind)} ({detail})") { SavesLocalTurn = true };
    }

    private static string Detail(string message)
    {
        var clean = new string((message ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();

        if (clean.Length == 0) return null;

        return clean.Length > AssistantRunnerLimits.MaxErrorMessageLength ? clean[..AssistantRunnerLimits.MaxErrorMessageLength] : clean;
    }

    public static string SentenceOf(AssistantRunErrorKind kind) => kind switch
    {
        AssistantRunErrorKind.HarnessNotSignedIn => "The assistant on your computer is not signed in. Sign in to it there, then send the message again.",
        AssistantRunErrorKind.HarnessCrashed => "The assistant on your computer stopped unexpectedly.",
        AssistantRunErrorKind.HarnessUnavailable => "The assistant on your computer could not be started.",
        AssistantRunErrorKind.HarnessLimitReached => "The assistant on your computer reached its usage limit.",
        _ => "The assistant on your computer could not answer."
    };
}
