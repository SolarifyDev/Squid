using System.Text.Json;
using Squid.Message.Commands.Machine;
using Squid.Message.Contracts;
using Squid.Message.Models.Deployments.Machine;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Machines.Validation;
using CommunicationStyleEnum = Squid.Message.Enums.CommunicationStyle;

namespace Squid.Core.Services.Machines;

public partial class MachineRegistrationService
{
    public async Task<RegisterMachineResponseData> RegisterKubernetesApiAsync(RegisterKubernetesApiCommand command, CancellationToken cancellationToken = default)
    {
        var endpoint = BuildKubernetesApiEndpoint(command);

        await ValidateKubernetesApiEndpointAsync(endpoint, command.SpaceId, command.EnvironmentIds, cancellationToken).ConfigureAwait(false);

        if (_protector != null) Security.EndpointSecretFields.Protect(endpoint, _protector);

        var machine = BuildKubernetesApiMachine(command, JsonSerializer.Serialize(endpoint));

        await EnsureUniqueNameAsync(machine.Name, command.SpaceId, cancellationToken).ConfigureAwait(false);
        await EnsureReferencesNotInOtherSpaceAsync(machine, cancellationToken).ConfigureAwait(false);
        await AssignDefaultPolicyAsync(machine, cancellationToken).ConfigureAwait(false);
        await _dataProvider.AddMachineAsync(machine, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new RegisterMachineResponseData
        {
            MachineId = machine.Id,
        };
    }

    // A new endpoint has nothing stored: a masked secret echoed back by a client is no secret at all.
    internal static KubernetesApiEndpointDto BuildKubernetesApiEndpoint(IKubernetesApiConnectionSettings command)
    {
        var endpoint = NewKubernetesApiEndpoint(command);

        Security.EndpointSecretFields.RestoreMasked(endpoint, null);

        return endpoint;
    }

    private static KubernetesApiEndpointDto NewKubernetesApiEndpoint(IKubernetesApiConnectionSettings command) => new()
    {
        ClusterUrl = command.ClusterUrl,
        Namespace = command.Namespace,
        SkipTlsVerification = command.SkipTlsVerification.ToString(),
        UsePodServiceAccount = command.UsePodServiceAccount,
        ProviderType = command.ProviderType,
        ProviderConfig = command.ProviderConfig,
        Proxy = command.Proxy,
        ResourceReferences = command.ResourceReferences,
        CommunicationStyle = nameof(CommunicationStyleEnum.KubernetesApi)
    };

    // Checked before anything is saved, by the same validator an edit uses.
    private async Task ValidateKubernetesApiEndpointAsync(KubernetesApiEndpointDto endpoint, int spaceId, IReadOnlyCollection<int> environmentIds, CancellationToken ct)
    {
        if (_targetValidator == null) return;

        await _targetValidator.ValidateAsync(endpoint, spaceId, environmentIds ?? Array.Empty<int>(), ct).ConfigureAwait(false);
    }

    private static Machine BuildKubernetesApiMachine(RegisterKubernetesApiCommand command, string endpointJson)
    {
        var serializedRoles = command.Roles != null ? JsonSerializer.Serialize(command.Roles) : null;
        var serializedEnvIds = command.EnvironmentIds != null ? JsonSerializer.Serialize(command.EnvironmentIds) : null;

        var machine = BuildMachineDefaults(
            command.MachineName ?? $"k8s-api-{Guid.NewGuid():N[..8]}",
            serializedRoles, serializedEnvIds, command.SpaceId, endpointJson, command.MachinePolicyId);

        return machine;
    }
}
