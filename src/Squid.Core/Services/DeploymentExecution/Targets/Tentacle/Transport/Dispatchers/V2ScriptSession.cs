using Halibut;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.Core.Services.DeploymentExecution.Tentacle.Dispatchers;

/// <summary>
/// The V2 conversation with an agent. V2 states reach the observer unflattened; Start is idempotent per
/// ticket on the agent (a repeated Start returns the known status and never runs the script twice), so —
/// unlike V1 — it is retried inside the same time budget as GetStatus. A lost Start response is therefore
/// recovered by the retry instead of surfacing as a pause.
/// </summary>
internal sealed class V2ScriptSession : IScriptAgentSession
{
    private readonly V2ScriptAgentClient _raw;
    private readonly RetryingScriptAgentClient _retrying;
    private readonly ScriptSessionContext _context;

    public V2ScriptSession(V2ScriptAgentClient raw, RetryingScriptAgentClient retrying, ScriptSessionContext context)
    {
        _raw = raw;
        _retrying = retrying;
        _context = context;
    }

    public ScriptProtocolVersion Version => ScriptProtocolVersion.V2;

    public bool ProbeFailureMeansUnknownTicket => false;

    public Func<Task<AgentScriptStatus>> PrepareStart(ScriptDispatchSpec spec)
    {
        var command = V2ScriptDispatcher.BuildCommand(spec);

        return () => _context.Retry.ExecuteAsync(() => _raw.StartAsync(command, spec.StopFenceEpoch), "StartScript", _context.Retry.StatusBudget, _context.Ct);
    }

    /// <summary>
    /// A single GetStatus. The agent answers a ticket whose record an earlier Complete released from its
    /// completion tombstone (Completed + the recorded exit code), so UnknownTicket here genuinely means the
    /// agent never saw the ticket (or the tombstone expired). No other call is made: a Cancel aimed at a
    /// ticket that turned out to be live would kill it, so it must never be used as a read.
    /// </summary>
    public Task<AgentScriptStatus> ProbeAsync(ScriptTicket ticket) => _retrying.GetStatusAsync(ticket, 0);

    public Task<AgentScriptStatus> CancelAsync(ScriptTicket ticket) => _retrying.CancelAsync(ticket, 0);

    public bool IsUnknownTicket(AgentScriptStatus probe) => probe == null || probe.State == AgentScriptState.UnknownTicket;

    public Task<ScriptExecutionResult> ObserveAsync(ScriptExecutionRequest request, ServiceEndPoint endpoint, ScriptTicket ticket, AgentScriptStatus initial)
        => _context.Observer.ObserveAgentScriptAsync(request.Machine, ObservedClient(request, endpoint), ticket, _context.ScriptTimeout, _context.Ct, request.Masker, initial, endpoint, request.OutputSink, request.ShouldCancelRemoteScript);

    // The cancel the observer sends mid-run (timeout, stop) takes the same V2 to V1 fall-back as the canceller: a rolled-back agent keeps its script running.
    private IScriptAgentClient ObservedClient(ScriptExecutionRequest request, ServiceEndPoint endpoint)
    {
        if (_context.Downgrade == null) return _retrying;

        var isStrictRequest = request.RequireStrictStopProof || request.RetainTicketOnTimeout;
        var verifyLegacy = isStrictRequest && request.StopProofRequired == false;
        return new V1FallbackCancelClient(_retrying,
            ticket => ProtocolDowngrade.CancelObservedAsync(this, _context, new CancelTarget(request.Machine.Id, endpoint, ticket),
                CancellationToken.None, allowLegacyStopConfirmation: verifyLegacy, waitForStop: isStrictRequest),
            verifyLegacy ? request.OnLegacyStopConfirmed : null);
    }
}
