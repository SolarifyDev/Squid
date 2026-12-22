using System.Text.Json;
using System.Text.Json.Serialization;
using Cronos;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Models.Machines;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Machines.HealthCheck;
using Squid.Core.Services.Machines.HealthCheck.Exceptions;

namespace Squid.Core.Services.Machines;

public interface IMachineHealthCheckService : IScopedDependency
{
    /// <summary>
    /// Active health-check probe — runs the per-style <c>IHealthCheckStrategy</c>
    /// (typically a Halibut Capabilities RPC for tentacles) and returns a
    /// structured outcome. Updates the capability cache + DB persistence
    /// (H2) atomically with the probe result.
    ///
    /// <para>H3 — return type changed from <c>Task</c> to
    /// <c>Task&lt;ManualHealthCheckResult&gt;</c> so FE / CLI can render
    /// "agent_unreachable" vs "agent ok, here are the new capabilities" without
    /// re-parsing the human-readable detail. Existing callers that ignore the
    /// result (<c>await svc.ManualHealthCheckAsync(...)</c>) are unaffected —
    /// the awaitable contract is preserved.</para>
    /// </summary>
    Task<ManualHealthCheckResult> ManualHealthCheckAsync(int machineId, CancellationToken cancellationToken = default);

    Task AutoHealthCheckForAllAsync(CancellationToken cancellationToken = default);
}

public class MachineHealthCheckService : IMachineHealthCheckService
{
    internal const int DefaultIntervalSeconds = 3600;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IMachineDataProvider _machineDataProvider;
    private readonly IMachinePolicyDataProvider _policyDataProvider;
    private readonly ITransportRegistry _transportRegistry;
    private readonly IMachineRuntimeCapabilitiesCache _capabilitiesCache;
    private readonly IMachineHealthCheckCoordinator _coordinator;

    public MachineHealthCheckService(IMachineDataProvider machineDataProvider, IMachinePolicyDataProvider policyDataProvider, ITransportRegistry transportRegistry, IMachineHealthCheckCoordinator coordinator, IMachineRuntimeCapabilitiesCache capabilitiesCache = null)
    {
        _machineDataProvider = machineDataProvider;
        _policyDataProvider = policyDataProvider;
        _transportRegistry = transportRegistry;
        _coordinator = coordinator;
        _capabilitiesCache = capabilitiesCache;
    }

    // Per-machine exclusivity (not global): a manual check is never blocked by a long sweep — it
    // only waits for a probe of THIS machine that is already running (at most one probe timeout),
    // and the machine is loaded inside the lock so the probe never records over a stale entity.
    public async Task<ManualHealthCheckResult> ManualHealthCheckAsync(int machineId, CancellationToken cancellationToken = default)
    {
        var checkedAt = DateTimeOffset.UtcNow;
        ManualHealthCheckResult result = null;

        var acquired = await _coordinator.TryRunForMachineAsync(machineId, _coordinator.ManualBusyWait, async () => result = await ManualHealthCheckLockedAsync(machineId, checkedAt, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

        return acquired ? result : BuildProbeInProgressResult(machineId, checkedAt);
    }

    private static ManualHealthCheckResult BuildProbeInProgressResult(int machineId, DateTimeOffset checkedAt) => new()
    {
        Successful = false,
        Detail = $"Another health check for machine {machineId} is still running — try again shortly.",
        ErrorCode = ManualHealthCheckErrorCodes.ProbeInProgress,
        CheckedAt = checkedAt
    };

    private async Task<ManualHealthCheckResult> ManualHealthCheckLockedAsync(int machineId, DateTimeOffset checkedAt, CancellationToken cancellationToken)
    {
        var machine = await _machineDataProvider.GetMachinesByIdAsync(machineId, cancellationToken).ConfigureAwait(false);

        if (machine == null)
            return new ManualHealthCheckResult
            {
                Successful = false,
                Detail = $"Machine {machineId} not found",
                ErrorCode = ManualHealthCheckErrorCodes.MachineNotFound,
                CheckedAt = checkedAt
            };

        if (machine.IsDisabled)
        {
            Log.Information("Skipping health check for disabled machine {MachineName}", machine.Name);
            return new ManualHealthCheckResult
            {
                Successful = false,
                Detail = $"Machine '{machine.Name}' is disabled — enable it before running a health check.",
                ErrorCode = ManualHealthCheckErrorCodes.MachineDisabled,
                CheckedAt = checkedAt
            };
        }

        var transport = ResolveTransport(machine);

        if (transport?.HealthChecker == null)
        {
            var detail = $"No health checker for {CommunicationStyleParser.Parse(machine.Endpoint)}";
            await RecordUnavailableAsync(machine, detail, cancellationToken).ConfigureAwait(false);
            return new ManualHealthCheckResult
            {
                Successful = false,
                Detail = detail,
                ErrorCode = ManualHealthCheckErrorCodes.NoHealthChecker,
                CheckedAt = checkedAt
            };
        }

        var connectivityPolicy = await LoadConnectivityPolicyAsync(machine, cancellationToken).ConfigureAwait(false);
        var healthCheckPolicy = await LoadHealthCheckPolicyAsync(machine, cancellationToken).ConfigureAwait(false);

        var probeResult = await RunAndRecordAsync(new Probe(machine, transport, connectivityPolicy, healthCheckPolicy, AskAgent: true), cancellationToken).ConfigureAwait(false);

        // Read cache POST-probe so the FE sees the freshly-written capabilities
        // (TentacleHealthCheckStrategy.CacheCapabilitiesFor writes during the
        // probe). If the cache miss (e.g. non-tentacle transport that doesn't
        // populate capabilities), AgentVersion / Os stay empty — that's fine,
        // the success flag + detail give the caller enough signal.
        var caps = _capabilitiesCache?.TryGet(machine.Id);

        return new ManualHealthCheckResult
        {
            Successful = probeResult.Healthy,
            Detail = probeResult.Detail ?? string.Empty,
            Cause = probeResult.Cause,
            ErrorCode = ResolveUnreachableErrorCode(probeResult.Healthy, connectivityPolicy),
            AgentVersion = caps?.AgentVersion ?? string.Empty,
            Os = caps?.Os ?? string.Empty,
            CheckedAt = checkedAt
        };
    }

    // A reachable probe has no error code. An unreachable one is a hard
    // agent_unreachable unless the machine policy's connectivity behaviour tolerates
    // offline targets (MayBeOfflineAndCanBeSkipped), in which case it is reported as
    // the benign offline_tolerated. Default / no policy → agent_unreachable (unchanged).
    private static string ResolveUnreachableErrorCode(bool healthy, MachineConnectivityPolicyDto connectivityPolicy)
    {
        if (healthy) return null;

        return MachineConnectivityEvaluator.AllowsOffline(connectivityPolicy)
            ? ManualHealthCheckErrorCodes.OfflineTolerated
            : ManualHealthCheckErrorCodes.AgentUnreachable;
    }

    public async Task AutoHealthCheckForAllAsync(CancellationToken cancellationToken = default)
    {
        var ran = await _coordinator.TryRunSweepAsync(SweepAsync, cancellationToken).ConfigureAwait(false);

        if (!ran)
            Log.Information("Skipping auto health check sweep: another sweep is already running");
    }

    private async Task SweepAsync(CancellationToken cancellationToken)
    {
        var dueMachineIds = await FindDueMachineIdsAsync(cancellationToken).ConfigureAwait(false);

        Log.Information("Running auto health check sweep for {Count} due machines", dueMachineIds.Count);

        await _coordinator.ForEachInScopeAsync(dueMachineIds, ProbeDueMachineInScopeAsync, cancellationToken).ConfigureAwait(false);

        Log.Information("Auto health check sweep completed for {Count} due machines", dueMachineIds.Count);
    }

    private async Task<IReadOnlyList<int>> FindDueMachineIdsAsync(CancellationToken cancellationToken)
    {
        // P1-D.8 (Phase-8): the health-check sweep is system-internal (runs
        // under InternalUser / Hangfire) and legitimately scans every space.
        // Use the explicitly-named cross-space method instead of the
        // (now obsolete) nullable-spaceId entry — makes the cross-space
        // intent visible at the call site. Least recently checked first, then
        // least recently attempted first, so a machine a previous sweep had to
        // defer is probed first in this one and one whose probe the deadline
        // cut goes behind the machines not started since.
        var machines = await _machineDataProvider.GetMachinesAllSpacesLeastRecentlyCheckedFirstAsync(cancellationToken).ConfigureAwait(false);
        var due = new List<Machine>();

        foreach (var machine in machines.Where(m => !m.IsDisabled))
        {
            if (await IsDueSafelyAsync(machine, cancellationToken).ConfigureAwait(false))
                due.Add(machine);
        }

        return _coordinator.InSweepOrder(due);
    }

    // A policy that cannot be evaluated counts as due so the per-machine probe hits the same
    // error and records the machine Unavailable, exactly as the sequential sweep did.
    private async Task<bool> IsDueSafelyAsync(Machine machine, CancellationToken cancellationToken)
    {
        try
        {
            var healthCheckPolicy = await LoadHealthCheckPolicyAsync(machine, cancellationToken).ConfigureAwait(false);

            return ShouldRunHealthCheck(machine, healthCheckPolicy);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Log.Error(ex, "Could not evaluate health check schedule for machine {MachineName}", machine.Name);

            return true;
        }
    }

    private static Task ProbeDueMachineInScopeAsync(ILifetimeScope scope, int machineId, CancellationToken cancellationToken)
        => scope.Resolve<MachineHealthCheckService>().ProbeDueMachineAsync(machineId, cancellationToken);

    // Runs in a fresh DI scope (own DbContext) so probes can run in parallel. Under the per-machine
    // lock the machine is reloaded and its due-ness re-checked, so a machine that a manual check
    // (or another replica's sweep) refreshed since the listing is not probed again.
    internal async Task ProbeDueMachineAsync(int machineId, CancellationToken cancellationToken)
    {
        var acquired = await _coordinator.TryRunForMachineAsync(machineId, TimeSpan.Zero, () => CheckDueMachineAsync(machineId, cancellationToken), cancellationToken).ConfigureAwait(false);

        if (!acquired)
            Log.Information("Skipping health check for machine {MachineId}: another probe is already running", machineId);
    }

    private async Task CheckDueMachineAsync(int machineId, CancellationToken cancellationToken)
    {
        var machine = await _machineDataProvider.GetMachinesByIdAsync(machineId, cancellationToken).ConfigureAwait(false);

        if (machine == null || machine.IsDisabled) return;

        try
        {
            await CheckAndRecordIfDueAsync(machine, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SweepBudgetExhaustedException ex)
        {
            Log.Information("Skipping health check for machine {MachineName}: {Reason}; it stays due for the next sweep", machine.Name, ex.Message);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Health check failed for machine {MachineName}", machine.Name);
            await RecordUnavailableAsync(machine, $"Health check error: {ex.Message}", cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CheckAndRecordIfDueAsync(Machine machine, CancellationToken cancellationToken)
    {
        var healthCheckPolicy = await LoadHealthCheckPolicyAsync(machine, cancellationToken).ConfigureAwait(false);

        if (!ShouldRunHealthCheck(machine, healthCheckPolicy)) return;

        var transport = ResolveTransport(machine);

        if (transport?.HealthChecker == null)
        {
            await RecordUnavailableAsync(machine, $"No health checker for {CommunicationStyleParser.Parse(machine.Endpoint)}", cancellationToken).ConfigureAwait(false);
            return;
        }

        var connectivityPolicy = await LoadConnectivityPolicyAsync(machine, cancellationToken).ConfigureAwait(false);

        await RunAndRecordAsync(new Probe(machine, transport, connectivityPolicy, healthCheckPolicy, AskAgent: false), cancellationToken).ConfigureAwait(false);
    }

    // ========================================================================
    // Core — single entry point, strategy decides how
    // ========================================================================

    /// <summary>One check of one machine. Somebody who asked for it, or follows an upgrade with it, hears what the agent says now (<paramref name="AskAgent"/>); the sweep makes do with its answer of up to a minute ago.</summary>
    private sealed record Probe(Machine Machine, IDeploymentTransport Transport, MachineConnectivityPolicyDto ConnectivityPolicy, MachineHealthCheckPolicyDto HealthCheckPolicy, bool AskAgent);

    private async Task<HealthCheckResult> RunAndRecordAsync(Probe probe, CancellationToken cancellationToken)
    {
        var machine = probe.Machine;

        Log.Information("Running health check for machine {MachineName} ({Style})", machine.Name, probe.Transport.CommunicationStyle);

        var timeout = _coordinator.ProbeTimeoutFor(probe.Transport.CommunicationStyle, probe.HealthCheckPolicy, probe.ConnectivityPolicy);
        var result = await _coordinator.RunProbeAsync(probeToken => StartProbeAsync(probe, probeToken), cancellationToken, timeout).ConfigureAwait(false);
        var status = result.Healthy ? MachineHealthStatus.Healthy : MachineHealthStatus.Unavailable;

        await RecordHealthStatusAsync(machine, status, result.Detail, cancellationToken).ConfigureAwait(false);

        Log.Information("Health check for {MachineName}: {Status}", machine.Name, status);

        return result;
    }

    // Noted the moment the probe actually starts (a deferred probe never gets here), with the clock HealthLastChecked is written with: a probe the sweep
    // deadline cuts records nothing, and this note is what moves its machine behind the machines not started since.
    private Task<HealthCheckResult> StartProbeAsync(Probe probe, CancellationToken probeToken)
    {
        _coordinator.NoteProbeStarted(probe.Machine.Id, DateTimeOffset.UtcNow);

        return probe.Transport.HealthChecker.CheckHealthAsync(probe.Machine, probe.ConnectivityPolicy, probeToken, probe.HealthCheckPolicy, probe.AskAgent);
    }

    // ========================================================================
    // Infrastructure
    // ========================================================================

    private async Task<Machine> LoadMachineAsync(int machineId, CancellationToken cancellationToken)
    {
        var machine = await _machineDataProvider.GetMachinesByIdAsync(machineId, cancellationToken).ConfigureAwait(false);

        if (machine == null)
            throw new InvalidOperationException($"Machine {machineId} not found");

        return machine;
    }

    private IDeploymentTransport ResolveTransport(Machine machine)
    {
        var style = CommunicationStyleParser.Parse(machine.Endpoint);
        return _transportRegistry.Resolve(style);
    }

    private async Task RecordHealthStatusAsync(Machine machine, MachineHealthStatus status, string detail, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;

        machine.UnavailableSince = ResolveUnavailableSince(machine.HealthStatus, machine.UnavailableSince, status, now);
        machine.HealthStatus = status;
        machine.HealthLastChecked = now;
        machine.HealthDetail = detail;

        await _machineDataProvider.UpdateMachineAsync(machine, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    // Track the FIRST instant a machine became Unavailable: stamp it on entry,
    // preserve it while the machine stays Unavailable, clear it once the machine
    // recovers to any non-Unavailable status. Pure so the transition is
    // unit-testable and the cleanup grace period measures continuous downtime.
    internal static DateTimeOffset? ResolveUnavailableSince(MachineHealthStatus previous, DateTimeOffset? previousUnavailableSince, MachineHealthStatus next, DateTimeOffset now)
    {
        if (next != MachineHealthStatus.Unavailable) return null;

        return previous == MachineHealthStatus.Unavailable ? previousUnavailableSince : now;
    }

    private Task RecordUnavailableAsync(Machine machine, string detail, CancellationToken cancellationToken)
        => RecordHealthStatusAsync(machine, MachineHealthStatus.Unavailable, detail, cancellationToken);

    // ========================================================================
    // Schedule helpers
    // ========================================================================

    internal static bool ShouldRunHealthCheck(Machine machine, MachineHealthCheckPolicyDto healthCheckPolicy)
    {
        var scheduleType = healthCheckPolicy?.HealthCheckScheduleType ?? HealthCheckScheduleType.Interval;

        if (scheduleType == HealthCheckScheduleType.Never) return false;
        if (machine.HealthLastChecked == null) return true;

        return scheduleType switch
        {
            HealthCheckScheduleType.Cron => IsCronDue(machine.HealthLastChecked.Value, healthCheckPolicy.HealthCheckCronExpression),
            _ => IsHealthCheckDue(machine.HealthLastChecked.Value, healthCheckPolicy?.HealthCheckIntervalSeconds ?? DefaultIntervalSeconds),
        };
    }

    internal static bool IsHealthCheckDue(DateTimeOffset lastCheckedUtc, int intervalSeconds)
    {
        var nextCheckDue = lastCheckedUtc.AddSeconds(intervalSeconds);

        return DateTimeOffset.UtcNow >= nextCheckDue;
    }

    internal static bool IsCronDue(DateTimeOffset lastChecked, string cronExpression)
    {
        if (string.IsNullOrWhiteSpace(cronExpression)) return false;

        try
        {
            var cron = CronExpression.Parse(cronExpression);
            var nextOccurrence = cron.GetNextOccurrence(lastChecked.UtcDateTime, inclusive: false);

            return nextOccurrence.HasValue && DateTime.UtcNow >= nextOccurrence.Value;
        }
        catch (CronFormatException)
        {
            Log.Warning("Invalid cron expression {CronExpression}, skipping schedule", cronExpression);
            return false;
        }
    }

    private async Task<MachineHealthCheckPolicyDto> LoadHealthCheckPolicyAsync(Machine machine, CancellationToken cancellationToken)
    {
        if (machine.MachinePolicyId == null) return null;

        var policy = await _policyDataProvider.GetByIdAsync(machine.MachinePolicyId.Value, cancellationToken).ConfigureAwait(false);

        if (policy == null) return null;

        return DeserializePolicy<MachineHealthCheckPolicyDto>(policy.MachineHealthCheckPolicy);
    }

    private async Task<MachineConnectivityPolicyDto> LoadConnectivityPolicyAsync(Machine machine, CancellationToken cancellationToken)
    {
        if (machine.MachinePolicyId == null) return null;

        var policy = await _policyDataProvider.GetByIdAsync(machine.MachinePolicyId.Value, cancellationToken).ConfigureAwait(false);

        if (policy == null) return null;

        return DeserializePolicy<MachineConnectivityPolicyDto>(policy.MachineConnectivityPolicy);
    }

    private static T DeserializePolicy<T>(string json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
