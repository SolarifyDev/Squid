using System.Text.Json;
using Squid.Message.Commands.Machine;
using Squid.Message.Models.Deployments.Machine;
using Squid.Core.Persistence.Entities.Deployments;
using CommunicationStyleEnum = Squid.Message.Enums.CommunicationStyle;

namespace Squid.Core.Services.Machines;

public partial class MachineRegistrationService
{
    public async Task<RegisterMachineResponseData> RegisterOpenClawAsync(RegisterOpenClawCommand command, CancellationToken cancellationToken = default)
    {
        var endpointJson = BuildOpenClawEndpointJson(command);
        var machine = BuildOpenClawMachine(command, endpointJson);

        await EnsureUniqueNameAsync(machine.Name, command.SpaceId, cancellationToken).ConfigureAwait(false);
        await EnsureReferencesNotInOtherSpaceAsync(machine, cancellationToken).ConfigureAwait(false);
        await AssignDefaultPolicyAsync(machine, cancellationToken).ConfigureAwait(false);
        await _dataProvider.AddMachineAsync(machine, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new RegisterMachineResponseData
        {
            MachineId = machine.Id,
        };
    }

    private string BuildOpenClawEndpointJson(RegisterOpenClawCommand command)
    {
        var endpoint = new OpenClawEndpointDto
        {
            CommunicationStyle = nameof(CommunicationStyleEnum.OpenClaw),
            BaseUrl = command.BaseUrl,
            InlineGatewayToken = command.InlineGatewayToken,
            InlineHooksToken = command.InlineHooksToken,
            ResourceReferences = command.ResourceReferences
        };

        Security.EndpointSecretFields.RestoreMasked(endpoint, null);

        // Encrypt the inline tokens at rest before they land in the endpoint JSON column. Idempotent + read-both;
        // without a protector (tests) they are stored as-is.
        if (_protector != null) Security.EndpointSecretFields.Protect(endpoint, _protector);

        return JsonSerializer.Serialize(endpoint);
    }

    private static Machine BuildOpenClawMachine(RegisterOpenClawCommand command, string endpointJson)
    {
        var serializedRoles = command.Roles != null ? JsonSerializer.Serialize(command.Roles) : null;
        var serializedEnvIds = command.EnvironmentIds != null ? JsonSerializer.Serialize(command.EnvironmentIds) : null;

        var machine = BuildMachineDefaults(
            command.MachineName ?? $"openclaw-{Guid.NewGuid():N}"[..20],
            serializedRoles, serializedEnvIds, command.SpaceId, endpointJson, command.MachinePolicyId);

        return machine;
    }
}
