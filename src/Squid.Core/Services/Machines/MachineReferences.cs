using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Json;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.Core.Services.Machines;

/// <summary>
/// The ids of other resources a machine stores, by kind: its environments, and the accounts and certificates its endpoint references. Its
/// target tags are names matched in its own space and its machine policy is shared by every space, so neither is a reference of a space.
/// </summary>
public static class MachineReferences
{
    public static IReadOnlyDictionary<ResourceKind, List<int>> Of(Machine machine)
    {
        var references = ReadEndpointReferences(machine.Endpoint);

        return new Dictionary<ResourceKind, List<int>>
        {
            [ResourceKind.Environment] = ReadEnvironmentIds(machine.EnvironmentIds),
            [ResourceKind.DeploymentAccount] = references.Select(r => r.AccountId).OfType<int>().ToList(),
            [ResourceKind.Certificate] = references.Select(r => r.CertificateId).OfType<int>().ToList()
        };
    }

    private static List<int> ReadEnvironmentIds(string json) => string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<List<int>>(json) ?? [];

    private static List<EndpointResourceReference> ReadEndpointReferences(string endpointJson) => string.IsNullOrWhiteSpace(endpointJson) ? [] : JsonSerializer.Deserialize<EndpointReferences>(endpointJson, SquidJsonDefaults.CaseInsensitive)?.ResourceReferences ?? [];

    private sealed class EndpointReferences
    {
        public List<EndpointResourceReference> ResourceReferences { get; set; }
    }
}
