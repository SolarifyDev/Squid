using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using TaskState = Squid.Core.Services.Deployments.ServerTask.TaskState;
using Squid.Message.Models.Deployments.Execution;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.Core.Services.Deployments.Checkpoints;

/// <summary>
/// Identifies a single in-flight script dispatch within a deployment task: the
/// target <paramref name="MachineId"/> plus the <paramref name="StepId"/> /
/// <paramref name="ActionId"/> that produced it. A parallel batch can dispatch
/// MORE THAN ONE script to the SAME machine at once (two <c>StartWithPrevious</c>
/// steps that share a target role), so the machine id alone is too coarse a key —
/// the second dispatch would re-attach to the first's recorded ticket and skip
/// its own script. Scoping the in-flight slot to the (machine, step, action)
/// dispatch unit keeps concurrent dispatches to one machine independent, and lets
/// a resumed run re-attach to EACH of them.
///
/// <para>The step/action are identified by their stable, process-unique <b>ids</b>,
/// NOT their display names — step and action names carry no uniqueness constraint
/// (the schema only enforces unique step_order / action_order), so two distinct
/// identically-named steps targeting one machine would otherwise collapse to the
/// same slot and re-open the very collision this prevents. The ids come from the
/// frozen process snapshot, so they are identical on a resumed run.</para>
/// </summary>
public readonly record struct DispatchSlot(int MachineId, int StepId, int ActionId);

/// <summary>
/// Durable record of scripts dispatched to a Halibut agent but not yet observed
/// to completion, persisted on the deployment checkpoint's
/// <see cref="DeploymentExecutionCheckpoint.InFlightScriptsJson"/> column so a
/// deployment resumed after a server crash can re-attach to a still-running
/// script (probe the agent with the same ScriptTicket) instead of launching a
/// duplicate. Keyed by <see cref="DispatchSlot"/> so two concurrent dispatches to
/// one machine (a parallel batch) never collide.
///
/// <para><b>Concurrency</b>: a parallel batch dispatches to several targets at
/// once, each recording its ticket AND probing for a re-attach ticket — all on
/// the one scoped <see cref="IRepository"/>/DbContext the Hangfire worker owns
/// for that task. Every DbContext access (the read-only <see cref="TryGetTicketAsync"/>
/// probe and the read-modify-write of the shared JSON column) takes a per-task
/// lock stripe (keyed by <c>serverTaskId</c>), so two parallel targets can never
/// drive two concurrent operations onto the shared context (EF would throw "a
/// second operation was started on this context instance"). Striping is bounded
/// (no per-task growth over the server's lifetime); two tasks hashing to the same
/// stripe serialise harmlessly, and a given task always maps to the same stripe
/// so all of its own access serialises. (Cross-process contention can't occur:
/// task ownership is exclusive.)</para>
///
/// <para><b>Fail-safe</b>: if the checkpoint row does not exist yet, recording
/// is silently skipped — the worst case is that resume re-dispatches (today's
/// behaviour) rather than re-attaching. The executor creates the row before any
/// dispatch, so this is only a defensive guard.</para>
/// </summary>
public interface IInFlightScriptStore : IScopedDependency
{
    Task RecordDispatchedAsync(int serverTaskId, DispatchSlot slot, string scriptTicket, CancellationToken cancellationToken = default);

    Task ClearAsync(int serverTaskId, DispatchSlot slot, CancellationToken cancellationToken = default);

    Task ClearIfCurrentAsync(int serverTaskId, DispatchSlot slot, string ticket, CancellationToken ct = default);

    Task<string?> TryGetTicketAsync(int serverTaskId, DispatchSlot slot, CancellationToken cancellationToken = default);

    Task<InFlightScript?> TryGetDispatchAsync(int serverTaskId, DispatchSlot slot, CancellationToken ct = default)
        => Task.FromResult<InFlightScript?>(null);

    /// <summary>
    /// Records the ticket together with the script-service protocol version it is dispatched with, in ONE
    /// write before the start RPC, so a resume re-attaches in the SAME dialect the script was started with
    /// (a record can never exist with a ticket but without its version). Abstract on purpose: a default that
    /// forwarded to the version-less overload would let an implementer that forgot to persist the version
    /// silently record every V2 dispatch as V1, and a resume would then probe the script in the wrong dialect.
    /// </summary>
    Task RecordDispatchedAsync(int serverTaskId, DispatchSlot slot, string scriptTicket, ScriptProtocolVersion protocol, CancellationToken cancellationToken = default);

    Task RecordOwnedDispatchAsync(int serverTaskId, DispatchSlot slot, string scriptTicket, ScriptProtocolVersion protocol, string leaseOwner, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This script ticket store cannot record dispatches under a lease.");

    Task RecordEndpointDispatchAsync(int serverTaskId, DispatchSlot slot, string scriptTicket, ScriptProtocolVersion protocol, ScriptDispatchEndpoint endpoint, string? leaseOwner, CancellationToken ct = default)
        => leaseOwner == null
            ? RecordDispatchedAsync(serverTaskId, slot, scriptTicket, protocol, ct)
            : RecordOwnedDispatchAsync(serverTaskId, slot, scriptTicket, protocol, leaseOwner, ct);

    /// <summary>
    /// The protocol version the slot's recorded script was dispatched with. A record written before version
    /// negotiation existed is <see cref="ScriptProtocolVersion.V1"/>; <see langword="null"/> means the store holds
    /// no record for the slot (no checkpoint row), which callers treat as V1. Abstract on purpose, like
    /// <see cref="RecordDispatchedAsync(int, DispatchSlot, string, ScriptProtocolVersion, CancellationToken)"/>: an
    /// implementer that forgot it would make every resume probe in V1 whatever was recorded.
    /// </summary>
    Task<ScriptProtocolVersion?> TryGetProtocolAsync(int serverTaskId, DispatchSlot slot, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every script recorded as in flight for the task (empty when none or no checkpoint row). Read-only; the default is "none known", i.e. an
    /// implementer that does not persist tickets has nothing to cancel.
    /// </summary>
    Task<IReadOnlyList<InFlightScript>> ListAsync(int serverTaskId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<InFlightScript>>(Array.Empty<InFlightScript>());

    /// <summary>
    /// Cross-task: is ANY deployment currently holding an in-flight script on <paramref name="machineId"/>?
    /// Scans the (small, retention-bounded) set of checkpoints that still carry in-flight entries — a
    /// checkpoint exists only for an active or paused deployment, and is deleted on success. The tentacle
    /// upgrade consults this before restarting a machine's agent, so it never kills a running deployment
    /// script. Read-only; no per-task lock needed (the caller owns its own scope).
    /// </summary>
    Task<bool> IsMachineBusyAsync(int machineId, CancellationToken cancellationToken = default);
}

public sealed class InFlightScriptStore(IRepository repository, IScopedDbGate dbGate = null) : IInFlightScriptStore
{
    // The per-task stripes below serialise a task's read-modify-write across scopes; this per-scope gate additionally keeps these calls off the
    // scope's DbContext while any other gated service (interruptions, checkpoints, feeds) is using it. Always taken before a stripe.
    private readonly IScopedDbGate _dbGate = dbGate ?? new ScopedDbGate();

    // Bounded lock stripes — one async gate per stripe, NOT one per task, so the
    // set never grows over the server's lifetime. A task always maps to the same
    // stripe (so its own RMW serialises); distinct tasks colliding on a stripe
    // just serialise harmlessly.
    private const int LockStripeCount = 64;

    private static readonly SemaphoreSlim[] Stripes =
        Enumerable.Range(0, LockStripeCount).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static SemaphoreSlim LockFor(int serverTaskId) => Stripes[(uint)serverTaskId % LockStripeCount];

    public Task RecordDispatchedAsync(int serverTaskId, DispatchSlot slot, string scriptTicket, CancellationToken cancellationToken = default)
        => MutateAsync(serverTaskId, current => InFlightScriptMap.Add(current, slot, scriptTicket), cancellationToken);

    public Task RecordDispatchedAsync(int serverTaskId, DispatchSlot slot, string scriptTicket, ScriptProtocolVersion protocol, CancellationToken cancellationToken = default)
        => MutateAsync(serverTaskId, current => InFlightScriptMap.Add(current, slot, scriptTicket, protocol), cancellationToken);

    public Task RecordOwnedDispatchAsync(int serverTaskId, DispatchSlot slot, string scriptTicket, ScriptProtocolVersion protocol, string leaseOwner, CancellationToken cancellationToken = default)
        => RecordUnderLeaseAsync(serverTaskId, slot, scriptTicket, protocol, leaseOwner, null, cancellationToken);

    public Task RecordEndpointDispatchAsync(int serverTaskId, DispatchSlot slot, string scriptTicket, ScriptProtocolVersion protocol, ScriptDispatchEndpoint endpoint, string? leaseOwner, CancellationToken ct = default)
        => leaseOwner == null
            ? MutateAsync(serverTaskId, current => InFlightScriptMap.Add(current, slot, scriptTicket, protocol, endpoint), ct)
            : RecordUnderLeaseAsync(serverTaskId, slot, scriptTicket, protocol, leaseOwner, endpoint, ct);

    private Task RecordUnderLeaseAsync(int serverTaskId, DispatchSlot slot, string scriptTicket, ScriptProtocolVersion protocol, string leaseOwner, ScriptDispatchEndpoint? endpoint, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        return _dbGate.RunAsync(async () =>
        {
            // Renew under a row lock so a concurrent reaper or cancellation cannot change
            // ownership/state between the lease check and the durable ticket write.
            await using var transaction = await repository.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var renewed = await repository.ExecuteUpdateAsync<ServerTaskEntity>(
                task => task.Id == serverTaskId && task.State == TaskState.Executing && task.LeaseOwner == leaseOwner,
                setters => setters.SetProperty(task => task.LeaseRenewedAt, task => DateTimeOffset.UtcNow),
                cancellationToken).ConfigureAwait(false);

            if (renewed != 1)
                throw new InvalidOperationException($"Task {serverTaskId} no longer holds the dispatch lease. The script was not dispatched.");

            await MutateStripedAsync(serverTaskId, current => InFlightScriptMap.Add(current, slot, scriptTicket, protocol, endpoint),
                cancellationToken, required: true).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task ClearAsync(int serverTaskId, DispatchSlot slot, CancellationToken cancellationToken = default)
        => MutateAsync(serverTaskId, current => InFlightScriptMap.Remove(current, slot), cancellationToken);

    public Task ClearIfCurrentAsync(int serverTaskId, DispatchSlot slot, string ticket, CancellationToken ct = default)
        => MutateAsync(serverTaskId, current => InFlightScriptMap.TryGet(current, slot) == ticket
            ? InFlightScriptMap.Remove(current, slot)
            : current, ct);

    public Task<string?> TryGetTicketAsync(int serverTaskId, DispatchSlot slot, CancellationToken cancellationToken = default)
        => ReadAsync(serverTaskId, json => InFlightScriptMap.TryGet(json, slot), cancellationToken);

    public Task<InFlightScript?> TryGetDispatchAsync(int serverTaskId, DispatchSlot slot, CancellationToken ct = default)
        => ReadAsync(serverTaskId, json => InFlightScriptMap.List(json).FirstOrDefault(script => script.Slot == slot), ct);

    public Task<ScriptProtocolVersion?> TryGetProtocolAsync(int serverTaskId, DispatchSlot slot, CancellationToken cancellationToken = default)
        => ReadAsync<ScriptProtocolVersion?>(serverTaskId, json => InFlightScriptMap.GetProtocol(json, slot), cancellationToken);

    public async Task<IReadOnlyList<InFlightScript>> ListAsync(int serverTaskId, CancellationToken cancellationToken = default)
        => await ReadAsync(serverTaskId, InFlightScriptMap.List, cancellationToken).ConfigureAwait(false) ?? Array.Empty<InFlightScript>();

    private Task<T> ReadAsync<T>(int serverTaskId, Func<string, T> project, CancellationToken cancellationToken)
        => _dbGate.RunAsync(() => ReadStripedAsync(serverTaskId, project, cancellationToken), cancellationToken);

    private async Task<T> ReadStripedAsync<T>(int serverTaskId, Func<string, T> project, CancellationToken cancellationToken)
    {
        // The read MUST take the same per-task stripe as the writes. A parallel
        // batch dispatches to several targets at once on one Hangfire worker, and
        // every target's reattach probe lands here on the SAME scoped DbContext —
        // an ungated read races a concurrent read/RMW and EF throws "a second
        // operation was started on this context instance". The stripe serialises
        // all of a task's DbContext access onto one writer.
        var gate = LockFor(serverTaskId);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var row = await repository.QueryNoTracking<DeploymentExecutionCheckpoint>(c => c.ServerTaskId == serverTaskId)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

            return row == null ? default : project(row.InFlightScriptsJson ?? "[]");
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<bool> IsMachineBusyAsync(int machineId, CancellationToken cancellationToken = default)
    {
        // Only checkpoints that still carry in-flight entries can match — a successful deployment's
        // checkpoint is deleted, so the scanned set is just the active/paused deployments. No per-task
        // stripe: this is a stand-alone read on the caller's own (upgrade) scope, not the deploy worker's.
        //
        // Both IDLE shapes are excluded at the DB layer: "[]" (the current seed + column default, and an
        // array emptied after add-then-remove) AND "{}" (the LEGACY object default, kept defensively for
        // rows written by older servers / not yet normalized by 20260615_align_inflight_scripts_default_
        // to_array.sql). Filtering both keeps the scan tight to checkpoints that genuinely hold an
        // in-flight entry. (ContainsMachine would return false for either idle shape anyway via its
        // parse-fallback, so this is a narrowing, not a correctness fix.)
        var jsons = await (
                from c in repository.QueryNoTracking<DeploymentExecutionCheckpoint>()
                join t in repository.QueryNoTracking<Persistence.Entities.Deployments.ServerTask>()
                    on c.ServerTaskId equals t.Id into tasks
                from t in tasks.DefaultIfEmpty()
                where c.InFlightScriptsJson != null
                      && c.InFlightScriptsJson != "[]"
                      && c.InFlightScriptsJson != "{}"
                      && (t == null || (t.State != TaskState.Success && t.State != TaskState.Failed && t.State != TaskState.Cancelled && t.State != TaskState.TimedOut))
                select c.InFlightScriptsJson)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return jsons.Any(json => InFlightScriptMap.ContainsMachine(json, machineId));
    }

    private Task MutateAsync(int serverTaskId, Func<string, string> mutate, CancellationToken cancellationToken)
        => _dbGate.RunAsync(() => MutateStripedAsync(serverTaskId, mutate, cancellationToken), cancellationToken);

    private async Task MutateStripedAsync(int serverTaskId, Func<string, string> mutate, CancellationToken cancellationToken, bool required = false)
    {
        var gate = LockFor(serverTaskId);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            while (true)
            {
                var row = await repository.QueryNoTracking<DeploymentExecutionCheckpoint>(c => c.ServerTaskId == serverTaskId)
                    .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

                if (row == null)
                {
                    if (required)
                        throw new InvalidOperationException($"No checkpoint exists for task {serverTaskId}. The script was not dispatched.");

                    return;
                }

                var previous = row.InFlightScriptsJson;
                var updated = mutate(previous ?? "[]");
                if (updated == previous) return;

                // A previous worker can finish an observation after another pod has
                // taken the lease. The process-local stripe cannot protect that write.
                var written = await repository.ExecuteUpdateAsync<DeploymentExecutionCheckpoint>(
                    c => c.ServerTaskId == serverTaskId && c.InFlightScriptsJson == previous,
                    s => s.SetProperty(c => c.InFlightScriptsJson, updated),
                    cancellationToken).ConfigureAwait(false);
                if (written == 1) return;
            }
        }
        finally
        {
            gate.Release();
        }
    }
}
