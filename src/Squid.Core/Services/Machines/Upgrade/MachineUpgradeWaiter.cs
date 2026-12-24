using Squid.Core.Services.AiAgents;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Plans;
using Squid.Core.Settings.Machines;
using Squid.Message.Enums.Machines;
using Squid.Message.Requests.Machines;

namespace Squid.Core.Services.Machines.Upgrade;

/// <summary>Waits for a machine's agent upgrade to end, whichever server sends it or hears the agent. Who may read the machine is for the caller to ask.</summary>
public interface IMachineUpgradeWaiter : IScopedDependency
{
    Task<MachineUpgradeProgressDto> WaitAsync(WaitMachineUpgradeRequest request, CancellationToken ct);
}

public sealed class MachineUpgradeWaiter(IMachineUpgradePulses pulses, ICallWaiter waiter, MachineUpgradeWaitSetting setting) : IMachineUpgradeWaiter
{
    /// <summary>The part of an upgrade that writes the log; until it begins, the log is the one of the upgrade before.</summary>
    private const string LoggedPhase = "B";

    public Task<MachineUpgradeProgressDto> WaitAsync(WaitMachineUpgradeRequest request, CancellationToken ct) => waiter.WaitAsync(new CallWait<MachineUpgradeProgressDto>(LiveTopic.MachineUpgrade(request.MachineId), look => LookAsync(request, look), upgrade => upgrade.State == MachineUpgradeState.Finished)
    {
        Describe = Describe,
        HasBegun = upgrade => upgrade.State != MachineUpgradeState.NotReported,
        Asked = TimeSpan.FromSeconds(Math.Clamp(request.WaitSeconds, WaitMachineUpgradeRequest.MinWaitSeconds, WaitMachineUpgradeRequest.MaxWaitSeconds)),
        InServer = TimeSpan.FromMinutes(setting.InServerWaitMinutes)
    }, ct);

    private async Task<MachineUpgradeProgressDto> LookAsync(WaitMachineUpgradeRequest request, CancellationToken ct)
    {
        var pulse = await pulses.ReadAsync(request.MachineId, ct).ConfigureAwait(false);
        var previous = request.AfterStartedAt ?? pulse.Dispatch?.PreviousStartedAt;
        var state = StateOf(pulse, previous);
        var answer = new MachineUpgradeProgressDto { MachineId = request.MachineId, State = state, TargetVersion = PersonText.Value(pulse.Dispatch?.TargetVersion), AfterStartedAt = previous };

        if (state is MachineUpgradeState.Running or MachineUpgradeState.Finished) AddReport(answer, pulse.Trace);

        return answer;
    }

    internal static MachineUpgradeState StateOf(MachineUpgradePulse pulse, DateTimeOffset? previous)
    {
        if (!IsOfThisUpgrade(pulse, previous)) return pulse.Dispatch == null ? MachineUpgradeState.NotReported : MachineUpgradeState.Starting;

        return UpgradeStatusClassifier.IsTerminal(pulse.Trace.Status.Status) ? MachineUpgradeState.Finished : MachineUpgradeState.Running;
    }

    // A machine reports its last upgrade until the next one says something, and its start tells the two apart. An agent too old to give one is taken at its word, but not when it calls an upgrade ended that Squid is still sending.
    private static bool IsOfThisUpgrade(MachineUpgradePulse pulse, DateTimeOffset? previous)
    {
        var status = pulse.Trace.Status;

        if (string.IsNullOrWhiteSpace(status?.Status)) return false;

        return status.StartedAt == null ? pulse.Dispatch == null || !UpgradeStatusClassifier.IsTerminal(status.Status) : status.StartedAt != previous;
    }

    private void AddReport(MachineUpgradeProgressDto answer, UpgradeTraceSnapshot trace)
    {
        answer.Status = PersonText.Value(trace.Status.Status);
        answer.TargetVersion = PersonText.Value(trace.Status.TargetVersion);
        answer.InstallMethod = PersonText.Value(trace.Status.InstallMethod);
        answer.Detail = PersonText.LongValue(trace.Status.Detail);
        answer.ExitCode = trace.Status.ExitCode;
        answer.StartedAt = trace.Status.StartedAt;
        answer.UpdatedAt = trace.Status.UpdatedAt;
        answer.Steps = trace.Events.TakeLast(setting.MaxSteps).Select(ToStep).ToList();
        answer.LastLogLine = trace.Events.Any(e => e.Phase == LoggedPhase) ? PersonText.Line(LastLineOf(trace.Log)) : null;
    }

    private static UpgradeEventDto ToStep(UpgradeEvent step) => new() { Timestamp = step.Timestamp, Phase = PersonText.Value(step.Phase), Kind = PersonText.Value(step.Kind), Message = PersonText.Line(step.Message) };

    private static string LastLineOf(string log) => (log ?? string.Empty).Split('\n').LastOrDefault(line => !string.IsNullOrWhiteSpace(line))?.Trim();

    private static string Describe(MachineUpgradeProgressDto upgrade)
    {
        if (upgrade.State == MachineUpgradeState.NotReported) return "The agent has not reported an upgrade";
        if (upgrade.State == MachineUpgradeState.Starting) return $"Sending the upgrade to {upgrade.TargetVersion} to the agent";

        var step = upgrade.Steps.LastOrDefault()?.Message;
        var parts = new[] { string.IsNullOrEmpty(step) ? upgrade.Status : step, upgrade.LastLogLine }.Where(part => !string.IsNullOrEmpty(part));

        return $"Upgrading the agent to {upgrade.TargetVersion}: {string.Join(" — ", parts)}";
    }
}
