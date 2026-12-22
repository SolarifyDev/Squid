using Squid.Api.Assistant.Runs.Exceptions;

namespace Squid.Api.Assistant.Runs;

public sealed partial class AssistantRunExecution
{
    // ── A person's own computer ─────────────────────────────────────────────

    // The server's worker takes a run of a person's own computer only to settle the approval it waited for (decided, or expired), never to call a model: still allowed → messages → settle (the plan is applied, once, by the server; the
    // placeholder is replaced by the real result; the run goes back to Queued for its computer with the outcome as its next input, all in one write) → hand back. A crash anywhere in it is taken over and settled again, as for the built-in engine.
    private async Task SettleForRunnerAsync()
    {
        EnsureSomethingToSettle();
        await LoadOwnerAsync();
        await EnsureStillAllowedForRunnerAsync();
        await LoadMessagesAsync();
        await ResolveAwaitedApprovalAsync();
        HandBackToRunner();
    }

    private void EnsureSomethingToSettle()
    {
        if (_ctx.Claim.Awaiting == null)
            throw new InvalidOperationException($"Run {_ctx.Claim.RunId} of a person's own computer was claimed with no approval to settle");
    }

    private async Task EnsureStillAllowedForRunnerAsync() => await gate.EnsureLocalAllowedAsync(_ctx.Owner, _ctx.Token);

    // The write that settled the run already queued it again: only the computer's waiting request is told, and this worker writes nothing more.
    private void HandBackToRunner()
    {
        _ctx.Heartbeat.Cancel();

        if (_ctx.Owner.RunnerId is { } runnerId) runnerWake.Signal(runnerId);

        throw new AssistantRunHandedToRunnerException(_ctx.Claim.RunId);
    }
}
