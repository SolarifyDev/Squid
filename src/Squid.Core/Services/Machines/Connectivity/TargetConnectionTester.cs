using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Core.Services.Machines.HealthCheck;
using Squid.Core.Services.Machines.Validation;
using Squid.Message.Commands.Machine;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.Core.Services.Machines.Connectivity;

/// <summary>
/// "Test connection" for deployment targets. A draft runs the same health check the sweep runs, through the same
/// transport and the same probe timeout, on a target that exists only in memory, so nothing is recorded. A saved target
/// runs its manual health check, which records the result as it always has. The cause is the one the transport's health
/// check gives (for Kubernetes, <c>KubernetesConnectionFailureClassifier</c> or the missing-setting message).
/// </summary>
public interface ITargetConnectionTester : IScopedDependency
{
    Task<ConnectionTestResult> TestDraftKubernetesApiAsync(TestKubernetesApiConnectionCommand draft, CancellationToken ct);

    Task<ConnectionTestResult> TestDraftOfSavedAsync(TestMachineConnectionDraftCommand draft, CancellationToken ct);

    Task<ConnectionTestResult> TestSavedAsync(int machineId, int? spaceId, CancellationToken ct);
}

public class TargetConnectionTester(ITransportRegistry transportRegistry, IMachineHealthCheckCoordinator coordinator, IMachineHealthCheckService healthCheckService, IMachineDataProvider machineDataProvider, IKubernetesApiTargetValidator targetValidator) : ITargetConnectionTester
{
    internal const string DraftTargetName = "connection test";
    internal const string ConnectedCause = "Connected: the cluster answered with these credentials.";
    internal const string UnexplainedCause = "The connection check failed; the output has the details.";

    // A new target is built as registering it would build it.
    public Task<ConnectionTestResult> TestDraftKubernetesApiAsync(TestKubernetesApiConnectionCommand draft, CancellationToken ct)
    {
        var machine = new Machine { Name = DraftTargetName, SpaceId = draft.SpaceId, Endpoint = JsonSerializer.Serialize(MachineRegistrationService.BuildKubernetesApiEndpoint(draft)) };

        return ValidateAndProbeAsync(machine, draft.EnvironmentIds ?? new List<int>(), ct);
    }

    // An edited target is the saved target with the draft applied as saving the edit would apply it.
    public async Task<ConnectionTestResult> TestDraftOfSavedAsync(TestMachineConnectionDraftCommand draft, CancellationToken ct)
    {
        var saved = await LoadInSpaceAsync(draft.MachineId, draft.SpaceId, ct).ConfigureAwait(false);

        EnsureKubernetesApi(saved);

        var machine = new Machine { Name = saved.Name, SpaceId = saved.SpaceId, EnvironmentIds = saved.EnvironmentIds, Endpoint = MachineService.MergeKubernetesApi(saved.Endpoint, AsEdit(draft)) };

        return await ValidateAndProbeAsync(machine, draft.EnvironmentIds ?? ReadEnvironmentIds(saved), ct).ConfigureAwait(false);
    }

    public async Task<ConnectionTestResult> TestSavedAsync(int machineId, int? spaceId, CancellationToken ct)
    {
        await LoadInSpaceAsync(machineId, spaceId, ct).ConfigureAwait(false);

        var result = await healthCheckService.ManualHealthCheckAsync(machineId, ct).ConfigureAwait(false);

        return Build(result.Successful, result.Cause, result.Detail);
    }

    private async Task<ConnectionTestResult> ValidateAndProbeAsync(Machine machine, IReadOnlyCollection<int> environmentIds, CancellationToken ct)
    {
        await targetValidator.ValidateAsync(JsonSerializer.Deserialize<KubernetesApiEndpointDto>(machine.Endpoint), machine.SpaceId, environmentIds, ct).ConfigureAwait(false);

        return await ProbeUnrecordedAsync(machine, CommunicationStyle.KubernetesApi, ct).ConfigureAwait(false);
    }

    private static UpdateMachineCommand AsEdit(IKubernetesApiConnectionSettings draft) => new()
    {
        ClusterUrl = draft.ClusterUrl,
        Namespace = draft.Namespace,
        SkipTlsVerification = draft.SkipTlsVerification,
        ProviderType = draft.ProviderType,
        ProviderConfig = draft.ProviderConfig,
        Proxy = draft.Proxy,
        UsePodServiceAccount = draft.UsePodServiceAccount,
        ResourceReferences = draft.ResourceReferences
    };

    private static void EnsureKubernetesApi(Machine machine)
    {
        var style = CommunicationStyleParser.Parse(machine.Endpoint);

        if (style != CommunicationStyle.KubernetesApi)
            throw new MachineEndpointUpdateNotApplicableException(machine.Id, style.ToString(), nameof(TestMachineConnectionDraftCommand.MachineId), nameof(CommunicationStyle.KubernetesApi));
    }

    private static List<int> ReadEnvironmentIds(Machine machine) => string.IsNullOrWhiteSpace(machine.EnvironmentIds) ? new List<int>() : JsonSerializer.Deserialize<List<int>>(machine.EnvironmentIds);

    // The probe timeout is the one the sweep uses for this transport, so a draft check is bounded exactly like a real one.
    private async Task<ConnectionTestResult> ProbeUnrecordedAsync(Machine machine, CommunicationStyle style, CancellationToken ct)
    {
        var transport = transportRegistry.Resolve(style);

        if (transport?.HealthChecker == null) return Build(false, null, $"No health check exists for {style} targets.");

        var timeout = coordinator.ProbeTimeoutFor(style, null);
        var result = await coordinator.RunProbeAsync(token => transport.HealthChecker.CheckHealthAsync(machine, null, token, askAgent: true), ct, timeout).ConfigureAwait(false);

        return Build(result.Healthy, result.Cause, result.Detail);
    }

    private async Task<Machine> LoadInSpaceAsync(int machineId, int? spaceId, CancellationToken ct)
    {
        var machine = await machineDataProvider.GetMachinesByIdAsync(machineId, ct).ConfigureAwait(false);

        if (machine == null || (spaceId.HasValue && machine.SpaceId != spaceId.Value))
            throw new MachineNotFoundException(machineId);

        return machine;
    }

    internal static ConnectionTestResult Build(bool successful, string cause, string output) => new()
    {
        Successful = successful,
        Cause = successful ? ConnectedCause : cause ?? UnexplainedCause,
        Output = output ?? string.Empty,
        CheckedAt = DateTimeOffset.UtcNow
    };
}
