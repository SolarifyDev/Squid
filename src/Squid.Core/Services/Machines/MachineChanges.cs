using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Events;
using Squid.Message.Enums;
using Squid.Message.Json;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.Machines;

/// <summary>
/// Describes what an edit of a deployment target changed, for its DocumentModified event. Endpoint settings are compared
/// field by field through the endpoint type of the target's communication style, so a secret in them (a proxy password,
/// an inline gateway token) is recorded as changed without its value.
/// </summary>
public static class MachineChanges
{
    public sealed record Snapshot(string Name, bool IsDisabled, string Roles, string EnvironmentIds, int? MachinePolicyId, string Endpoint);

    public static Snapshot Capture(Machine machine) => new(machine.Name, machine.IsDisabled, machine.Roles, machine.EnvironmentIds, machine.MachinePolicyId, machine.Endpoint);

    public static List<DocumentFieldChange> Describe(Snapshot before, Machine after, CommunicationStyle style)
    {
        var changes = new[]
        {
            DocumentChangeDiff.Value(nameof(Machine.Name), before.Name, after.Name),
            DocumentChangeDiff.Value(nameof(Machine.IsDisabled), before.IsDisabled.ToString(), after.IsDisabled.ToString()),
            DocumentChangeDiff.Value(nameof(Machine.Roles), before.Roles, after.Roles),
            DocumentChangeDiff.Value(nameof(Machine.EnvironmentIds), before.EnvironmentIds, after.EnvironmentIds),
            DocumentChangeDiff.Value(nameof(Machine.MachinePolicyId), before.MachinePolicyId?.ToString(), after.MachinePolicyId?.ToString())
        }.Where(c => c != null).ToList();

        changes.AddRange(DescribeEndpoint(before.Endpoint, after.Endpoint, style));

        return changes;
    }

    /// <summary>True when the changes touch what a connection check depends on: the endpoint or the environments.</summary>
    public static bool TouchesConnection(IEnumerable<DocumentFieldChange> changes) => changes.Any(c => c.Field == nameof(Machine.EnvironmentIds) || c.Field == nameof(Machine.Endpoint) || c.Field.StartsWith(nameof(Machine.Endpoint) + ".", StringComparison.Ordinal));

    // An endpoint of a style without a known shape is reported as changed without values: it may hold anything.
    private static IEnumerable<DocumentFieldChange> DescribeEndpoint(string before, string after, CommunicationStyle style)
    {
        if (string.Equals(before, after, StringComparison.Ordinal)) return Array.Empty<DocumentFieldChange>();

        var type = EndpointType(style);

        if (type == null) return new[] { DocumentChangeDiff.Secret(nameof(Machine.Endpoint), before, after) };

        return DocumentChangeDiff.Compare(Read(before, type), Read(after, type), nameof(Machine.Endpoint));
    }

    internal static Type EndpointType(CommunicationStyle style) => style switch
    {
        CommunicationStyle.KubernetesApi => typeof(KubernetesApiEndpointDto),
        CommunicationStyle.KubernetesAgent => typeof(KubernetesAgentEndpointDto),
        CommunicationStyle.OpenClaw => typeof(OpenClawEndpointDto),
        CommunicationStyle.Ssh => typeof(SshEndpointDto),
        CommunicationStyle.TentaclePolling => typeof(TentaclePollingEndpointDto),
        CommunicationStyle.TentacleListening => typeof(TentacleListeningEndpointDto),
        _ => null
    };

    private static object Read(string json, Type type)
    {
        if (string.IsNullOrEmpty(json)) return null;

        try { return JsonSerializer.Deserialize(json, type, SquidJsonDefaults.CaseInsensitive); }
        catch (JsonException) { return null; }
    }
}
