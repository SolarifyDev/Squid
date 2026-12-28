using System.Diagnostics;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.Core.Services.DeploymentExecution.Tentacle.Dispatchers;

/// <summary>
/// Adapts the raw V2 client to <see cref="IScriptAgentClient"/>. Every V2 state and outcome keeps its own
/// neutral value — nothing is folded into an exit code. A value the contract forbids (the wire
/// <c>Unspecified</c> default, or a completed outcome without a final status) is a protocol violation, not
/// something to interpret.
/// </summary>
internal sealed class V2ScriptAgentClient : IScriptAgentClient, IStopRetryingAware
{
    private readonly IAsyncScriptServiceV2 _inner;
    private readonly TimeSpan _statusWait;
    private readonly TimeSpan _scriptTimeout;
    private readonly CancellationToken _ct;
    internal bool FenceUnknownTicket { get; init; }
    private CancellationToken _agentGone;
    private long? _firstAsked;

    public V2ScriptAgentClient(IAsyncScriptServiceV2 inner, TimeSpan statusWait, TimeSpan scriptTimeout, CancellationToken ct)
    {
        _inner = inner;
        _statusWait = statusWait;
        _scriptTimeout = scriptTimeout;
        _ct = ct;
    }

    public void BindStopRetrying(CancellationToken stopRetrying) => _agentGone = stopRetrying;

    public async Task<AgentScriptStatus> StartAsync(StartScriptCommandV2 command, string epoch = null)
        => ToNeutral(await (epoch == null ? _inner.StartScriptAsync(command) : _inner.StartScriptWithFenceAsync(command, epoch)).ConfigureAwait(false));

    public async Task<AgentScriptStatus> GetStatusAsync(ScriptTicket ticket, long lastLogSequence)
    {
        if (_statusWait <= TimeSpan.Zero) return ToNeutral(await _inner.GetStatusAsync(new ScriptStatusRequestV2(ticket, lastLogSequence)).ConfigureAwait(false));

        var held = _inner.GetStatusAsync(new ScriptStatusRequestV2(ticket, lastLogSequence) { WaitMilliseconds = WaitWithinTheScriptsLimit() });

        return ToNeutral(await LeaveWhenInterruptedAsync(held).ConfigureAwait(false));
    }

    // The observer checks the script's limit between calls only, so no call may be held past it: a silent script would run on until the call ends.
    private int WaitWithinTheScriptsLimit()
    {
        _firstAsked ??= Stopwatch.GetTimestamp();

        var left = _scriptTimeout - Stopwatch.GetElapsedTime(_firstAsked.Value);

        return (int)Math.Max(1, Math.Ceiling(Math.Min(left.TotalMilliseconds, _statusWait.TotalMilliseconds)));
    }

    // Halibut's proxies take no token, so a stop, or an agent found gone, leaves the held call behind instead of sitting it out: a cancel
    // goes over another of the agent's connections, and makes it answer the held call too.
    private async Task<ScriptStatusResponseV2> LeaveWhenInterruptedAsync(Task<ScriptStatusResponseV2> held)
    {
        _ = held.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(_ct, _agentGone);

        return await held.WaitAsync(interrupted.Token).ConfigureAwait(false);
    }

    public async Task<AgentScriptStatus> CancelAsync(ScriptTicket ticket, long lastLogSequence)
        => ToNeutral(await _inner.CancelScriptAsync(new CancelScriptCommandV2(ticket, lastLogSequence)
        {
            FenceUnknownTicket = FenceUnknownTicket
        }).ConfigureAwait(false));

    public async Task<AgentScriptCompletion> CompleteAsync(ScriptTicket ticket, long lastLogSequence)
        => ToNeutral(await _inner.CompleteScriptAsync(new CompleteScriptCommandV2(ticket, lastLogSequence)).ConfigureAwait(false));

    internal static AgentScriptStatus ToNeutral(ScriptStatusResponseV2 response)
        => new(response.Ticket, ToNeutral(response.State), response.ExitCode, response.Logs ?? new List<ProcessOutput>(), response.NextLogSequence)
        {
            Waited = response.Waited,
            StopConfirmed = response.StopConfirmed,
            KnownTicketStopConfirmed = response.KnownTicketStopConfirmed,
            StartFenceEpoch = response.StartFenceEpoch
        };

    internal static AgentScriptCompletion ToNeutral(CompleteScriptResponseV2 response)
    {
        var outcome = ToNeutral(response.Outcome);
        var final = response.FinalStatus == null ? null : ToNeutral(response.FinalStatus);

        if (final == null && outcome is AgentCompleteOutcome.Completed or AgentCompleteOutcome.NotYetComplete)
            throw new AgentProtocolViolationException($"CompleteScript answered {response.Outcome} without a final status");

        return new AgentScriptCompletion(outcome, final);
    }

    private static AgentScriptState ToNeutral(ScriptStateV2 state) => state switch
    {
        ScriptStateV2.Pending => AgentScriptState.Pending,
        ScriptStateV2.Running => AgentScriptState.Running,
        ScriptStateV2.Completed => AgentScriptState.Completed,
        ScriptStateV2.UnknownTicket => AgentScriptState.UnknownTicket,
        ScriptStateV2.ResultLost => AgentScriptState.ResultLost,
        _ => throw new AgentProtocolViolationException($"script state {state} is not a defined state")
    };

    private static AgentCompleteOutcome ToNeutral(CompleteScriptOutcomeV2 outcome) => outcome switch
    {
        CompleteScriptOutcomeV2.Completed => AgentCompleteOutcome.Completed,
        CompleteScriptOutcomeV2.AlreadyCompleted => AgentCompleteOutcome.AlreadyCompleted,
        CompleteScriptOutcomeV2.UnknownTicket => AgentCompleteOutcome.UnknownTicket,
        CompleteScriptOutcomeV2.NotYetComplete => AgentCompleteOutcome.NotYetComplete,
        _ => throw new AgentProtocolViolationException($"complete outcome {outcome} is not a defined outcome")
    };
}
