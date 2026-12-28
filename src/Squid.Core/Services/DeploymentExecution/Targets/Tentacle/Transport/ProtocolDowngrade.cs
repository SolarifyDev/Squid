using Halibut;
using Squid.Core.Halibut.Resilience;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.Core.Services.DeploymentExecution.Tentacle;

/// <summary>
/// The one definition of "this V2 call failed because the agent was downgraded to V1", shared by every path that addresses a script over V2 (start,
/// resume probe, cancel). A V1-only agent answers a V2 call with a plain transport error the classifier treats as a blip, so a failure alone proves
/// nothing: the agent is asked what it advertises, and only an answer that no longer lists V2 licenses the V1 fall-back.
/// </summary>
internal static class ProtocolDowngrade
{
    /// <summary>A V2 call that failed in a way a V1-only agent would also produce: a transport blip, or the service/method being absent.</summary>
    internal static bool IsPossibleMismatch(ScriptProtocolVersion version, Exception ex)
        => version == ScriptProtocolVersion.V2 && (TransientFailureClassifier.IsTransient(ex) || TransientFailureClassifier.IsServiceMissing(ex));

    /// <summary>True only when the agent ANSWERED a capabilities call and no longer lists V2; an unanswered call (or no refresher) proves nothing.</summary>
    internal static async Task<bool> AgentWithdrewV2Async(IMachineCapabilitiesRefresher refresher, int machineId, ServiceEndPoint endpoint, CancellationToken ct)
    {
        if (refresher == null) return false;

        var capabilities = await refresher.RefreshFromAgentAsync(machineId, endpoint, ct).ConfigureAwait(false);

        return capabilities != null && !capabilities.SupportsScriptServiceV2;
    }

    /// <summary>Legacy completion is eligible only when the pinned Agent answers a live capability check without stop-proof support.</summary>
    internal static async Task<bool> AgentAllowsLegacyStopConfirmationAsync(IMachineCapabilitiesRefresher refresher, int machineId, ServiceEndPoint endpoint, CancellationToken ct)
    {
        if (refresher == null) return false;

        var capabilities = await refresher.RefreshFromAgentAsync(machineId, endpoint, ct).ConfigureAwait(false);
        return CapabilitiesAllowLegacyStopConfirmation(capabilities);
    }

    internal static bool CapabilitiesAllowLegacyStopConfirmation(MachineRuntimeCapabilities capabilities)
        => capabilities != null && !capabilities.IsMacOS && !capabilities.RequiresScriptStopProof
            && capabilities.SupportedServices.Any(service =>
                string.Equals(service, "IScriptService/v1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(service, ScriptServiceCapabilities.V2, StringComparison.OrdinalIgnoreCase));

    internal static async Task<CancelOutcome> CancelObservedAsync(IScriptAgentSession session, ScriptSessionContext context, CancelTarget target,
        CancellationToken ct, bool allowLegacyStopConfirmation, bool waitForStop = true)
    {
        var time = context.Downgrade?.Time ?? TimeProvider.System;
        var total = context.Retry.CancelBudget + (context.Downgrade?.Grace ?? HalibutInFlightScriptCanceller.DefaultCancelGrace);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var timer = ArmDeadline(deadline, total, time);
        var verifyLegacyTicket = allowLegacyStopConfirmation
            && await AgentAllowsLegacyStopConfirmationAsync(context.Downgrade?.Refresher, target.MachineId, target.Endpoint, deadline.Token).ConfigureAwait(false);

        return await CancelAsync(session, context, target, deadline.Token, waitForStop: waitForStop, verifyLegacyTicket: verifyLegacyTicket).ConfigureAwait(false);
    }

    /// <summary>What a fall-back cancel needs after the V2 attempt besides the capabilities refresh (which has its own, configurable bound): room for the V1 call to retry a blip or two.</summary>
    internal static readonly TimeSpan V1CancelReserve = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Cancels a script over the version it runs under — and, for the one cancel of one script, shares ONE deadline of cancel budget + grace across the
    /// V2 attempt, the capabilities refresh and the V1 retry (the caller may be an HTTP request). A V2 cancel that fails because the agent was downgraded
    /// since (a pod rollback keeps its script pods) is retried over V1: both dialects share one agent script state, so a V1 cancel of a V2 ticket is valid.
    /// After <see cref="V2Share"/> of that deadline the agent is asked what it advertises, so the refresh and the V1 call always keep their reserve: a
    /// rolled-back agent answers V2 with transport errors the retry loop would otherwise keep retrying for the whole budget. The share only decides WHEN to
    /// ask: an agent that still advertises V2 (or does not answer) is given the rest of the deadline on the same V2 cancel, never a second one. Used by the
    /// in-flight canceller and by the observer's mid-run cancel, so both treat a downgraded agent alike. Any other failure propagates unchanged.
    /// </summary>
    internal static async Task<CancelOutcome> CancelAsync(IScriptAgentSession session, ScriptSessionContext context, CancelTarget target, CancellationToken ct, bool waitForStop = false, bool verifyLegacyTicket = false)
    {
        var time = context.Downgrade?.Time ?? TimeProvider.System;
        var total = context.Retry.CancelBudget + (context.Downgrade?.Grace ?? HalibutInFlightScriptCanceller.DefaultCancelGrace);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var deadlineTimer = ArmDeadline(deadline, total, time);

        using var v2Deadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var v2Timer = ArmDeadline(v2Deadline, V2Share(session, context, total), time);

        var v2Cancel = CancelWithOwnershipProbeAsync(session, target.Ticket, verifyLegacyTicket, deadline.Token);
        v2Cancel.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        try
        {
            var outcome = await v2Cancel.WaitAsync(v2Deadline.Token).ConfigureAwait(false);
            return await ReadCancelOutcomeAsync(session, target.Ticket, outcome, waitForStop, time, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ShouldTryV1(session, context, ex, v2Deadline, deadline))
        {
            var withdrew = await AgentWithdrewV2Async(context.Downgrade.Refresher, target.MachineId, target.Endpoint, deadline.Token).ConfigureAwait(false);

            if (withdrew) return await CancelOverV1Async(context, target, ex, deadline.Token, waitForStop, verifyLegacyTicket, time).ConfigureAwait(false);

            // Still V2 (or no answer): the V2 cancel under way is the one to finish. A failed one rethrows its own failure, a slow one keeps the whole deadline.
            var outcome = await v2Cancel.WaitAsync(deadline.Token).ConfigureAwait(false);
            return await ReadCancelOutcomeAsync(session, target.Ticket, outcome, waitForStop, time, deadline.Token).ConfigureAwait(false);
        }
    }

    /// <summary>A V2 cancel may be left behind (the agent withdrew V2, or the deadline ran out): its later failure must not surface as an unobserved task exception.</summary>
    private static Task<AgentScriptStatus> ObserveFailure(Task<AgentScriptStatus> cancel)
    {
        cancel.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        return cancel;
    }

    /// <summary>
    /// How much of the one deadline the V2 attempt may spend: all of it when no fall-back can follow, otherwise what is left after the reserve (the refresh
    /// timeout plus <see cref="V1CancelReserve"/>), but never under a quarter of it so a small configured budget still gives V2 a real attempt.
    /// </summary>
    internal static TimeSpan V2Share(IScriptAgentSession session, ScriptSessionContext context, TimeSpan total)
    {
        if (context.Downgrade?.Refresher == null || session.Version != ScriptProtocolVersion.V2) return total;

        var reserve = context.Downgrade.Refresher.RefreshTimeout + V1CancelReserve;

        return TimeSpan.FromTicks(Math.Max((total - reserve).Ticks, total.Ticks / 4));
    }

    private static ITimer ArmDeadline(CancellationTokenSource source, TimeSpan after, TimeProvider time)
        => time.CreateTimer(static state =>
        {
            try { ((CancellationTokenSource)state).Cancel(); }
            catch (ObjectDisposedException) { /* deadline completed and disposed concurrently */ }
        }, source, after, Timeout.InfiniteTimeSpan);

    /// <summary>A V2 cancel that failed like a V1-only agent would answer, or whose share of the deadline ran out while the overall deadline (and the caller) still stand: either way, ask the agent.</summary>
    private static bool ShouldTryV1(IScriptAgentSession session, ScriptSessionContext context, Exception ex, CancellationTokenSource v2Deadline, CancellationTokenSource deadline)
    {
        if (context.Downgrade == null) return false;

        var shareSpent = ex is OperationCanceledException && v2Deadline.IsCancellationRequested && !deadline.IsCancellationRequested;

        return IsPossibleMismatch(session.Version, ex) || (session.Version == ScriptProtocolVersion.V2 && shareSpent);
    }

    private static async Task<CancelOutcome> CancelOverV1Async(ScriptSessionContext context, CancelTarget target, Exception v2Failure, CancellationToken deadline, bool waitForStop, bool verifyLegacyTicket, TimeProvider time)
    {
        Log.Warning(v2Failure, "[Cancel] Agent of machine {MachineId} no longer advertises script service V2; cancelling V2 ticket {Ticket} over V1", target.MachineId, target.Ticket.TaskId);

        var v1 = context.Downgrade.Selector.ForVersion(ScriptProtocolVersion.V1).Open(target.Endpoint, context);

        var outcome = await CancelWithOwnershipProbeAsync(v1, target.Ticket, verifyLegacyTicket, deadline).WaitAsync(deadline).ConfigureAwait(false);
        return await ReadCancelOutcomeAsync(v1, target.Ticket, outcome, waitForStop, time, deadline).ConfigureAwait(false);
    }

    private static async Task<CancelOutcome> CancelWithOwnershipProbeAsync(IScriptAgentSession session, ScriptTicket ticket, bool verifyLegacyTicket, CancellationToken deadline)
    {
        var known = false;
        if (verifyLegacyTicket)
        {
            try
            {
                var probe = await session.ProbeAsync(ticket).WaitAsync(deadline).ConfigureAwait(false);
                known = probe?.Ticket?.TaskId == ticket.TaskId
                    && probe.State is AgentScriptState.Running or AgentScriptState.Completed
                    && !session.IsUnknownTicket(probe);
            }
            catch (Exception ex) when (!deadline.IsCancellationRequested)
            {
                // Still send Cancel, but an unknown/unreachable legacy ticket is not stop evidence.
                Log.Debug(ex, "[Cancel] Could not establish legacy ownership of ticket {Ticket}", ticket.TaskId);
            }
        }

        return new CancelOutcome(session.Version, await ObserveFailure(session.CancelAsync(ticket)).WaitAsync(deadline).ConfigureAwait(false), known);
    }

    private static async Task<CancelOutcome> ReadCancelOutcomeAsync(IScriptAgentSession session, ScriptTicket ticket, CancelOutcome outcome, bool waitForStop, TimeProvider time, CancellationToken deadline)
    {
        var status = outcome.Status;
        if (waitForStop)
        {
            // A pending cancel may have met a Start that then failed before publishing
            // a process. Retry Cancel so the agent can persist a fence and acknowledge it.
            for (var attempt = 0; attempt < 10 && !status.IsTerminal; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), time, deadline).ConfigureAwait(false);
                status = await ObserveFailure(session.CancelAsync(ticket)).WaitAsync(deadline).ConfigureAwait(false);
            }
        }

        return outcome with { Status = status };
    }
}

/// <summary>The script a cancel addresses: its machine (for the capabilities check), the endpoint to reach it on and its ticket.</summary>
internal sealed record CancelTarget(int MachineId, ServiceEndPoint Endpoint, ScriptTicket Ticket);

/// <summary>The version that carried the cancel and the status the agent answered.</summary>
internal sealed record CancelOutcome(ScriptProtocolVersion Version, AgentScriptStatus Status, bool LegacyTicketKnown = false);

/// <summary>
/// The V2 client the observer polls, with its cancel routed through <see cref="ProtocolDowngrade.CancelAsync"/>. Everything else, including the
/// stop-retrying binding the observer's liveness handling relies on, is the wrapped retrying client's.
/// </summary>
internal sealed class V1FallbackCancelClient : IScriptAgentClient, IStopRetryingAware
{
    private readonly IScriptAgentClient _inner;
    private readonly Func<ScriptTicket, Task<CancelOutcome>> _cancel;
    private readonly Func<ScriptTicket, Task> _onLegacyStopConfirmed;

    public V1FallbackCancelClient(IScriptAgentClient inner, Func<ScriptTicket, Task<CancelOutcome>> cancel, Func<ScriptTicket, Task> onLegacyStopConfirmed = null)
    {
        _inner = inner;
        _cancel = cancel;
        _onLegacyStopConfirmed = onLegacyStopConfirmed;
    }

    public void BindStopRetrying(CancellationToken stopRetrying)
    {
        if (_inner is IStopRetryingAware aware) aware.BindStopRetrying(stopRetrying);
    }

    public Task<AgentScriptStatus> GetStatusAsync(ScriptTicket ticket, long lastLogSequence) => _inner.GetStatusAsync(ticket, lastLogSequence);

    public async Task<AgentScriptStatus> CancelAsync(ScriptTicket ticket, long lastLogSequence)
    {
        var outcome = await _cancel(ticket).ConfigureAwait(false);
        var status = outcome.Status;
        var legacyConfirmed = outcome.LegacyTicketKnown && status.State == AgentScriptState.Completed
            && status.Ticket?.TaskId == ticket.TaskId
            && status.ExitCode != Squid.Message.Constants.ScriptExitCodes.UnknownResult
            && !status.StopConfirmed && !status.KnownTicketStopConfirmed && string.IsNullOrEmpty(status.StartFenceEpoch);

        if (!legacyConfirmed) return status;

        if (_onLegacyStopConfirmed != null)
            await _onLegacyStopConfirmed(ticket).ConfigureAwait(false);
        return status with { LegacyTicketStopConfirmed = true };
    }

    public Task<AgentScriptCompletion> CompleteAsync(ScriptTicket ticket, long lastLogSequence) => _inner.CompleteAsync(ticket, lastLogSequence);
}
