using System.Text.Json;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Models.Deployments.Usage;

namespace Squid.Core.Services.Deployments.Usage;

/// <summary>
/// Finds what still refers to an account or certificate, so a delete can refuse instead of leaving a deployment target,
/// machine policy or variable pointing at nothing. Every place that stores an account or certificate id is read here:
/// <list type="bullet">
///   <item>deployment target endpoints (<c>ResourceReferences</c>, any communication style) — accounts and certificates;</item>
///   <item>machine policies (<c>MachineUpdatePolicy.TentacleUpdateAccountId</c>) — accounts;</item>
///   <item>variables of type Certificate (the value is the certificate id) — certificates.</item>
/// </list>
/// A variable of a project the caller may not see still counts, as one <see cref="ResourceUsage.IsHidden"/> entry that says nothing about it.
/// </summary>
public interface IResourceUsageFinder : IScopedDependency
{
    Task<List<ResourceUsage>> FindAccountUsagesAsync(IReadOnlyCollection<int> accountIds, CancellationToken ct);

    Task<List<ResourceUsage>> FindCertificateUsagesAsync(IReadOnlyCollection<int> certificateIds, CancellationToken ct);
}

public class ResourceUsageFinder(IRepository repository, IResourceScopeFilter scopeFilter) : IResourceUsageFinder
{
    public const string DeploymentTarget = "deployment target";
    private const string MachinePolicyKind = "machine policy";
    private const string VariableKind = "variable";

    private static readonly EndpointResourceType[] CertificateReferenceTypes = { EndpointResourceType.ClientCertificate, EndpointResourceType.ClusterCertificate };

    public async Task<List<ResourceUsage>> FindAccountUsagesAsync(IReadOnlyCollection<int> accountIds, CancellationToken ct)
    {
        if (accountIds.Count == 0) return new();

        var usages = await FindTargetUsagesAsync(accountIds, new[] { EndpointResourceType.AuthenticationAccount }, ct).ConfigureAwait(false);

        usages.AddRange(await FindMachinePolicyUsagesAsync(accountIds, ct).ConfigureAwait(false));

        return usages;
    }

    public async Task<List<ResourceUsage>> FindCertificateUsagesAsync(IReadOnlyCollection<int> certificateIds, CancellationToken ct)
    {
        if (certificateIds.Count == 0) return new();

        var usages = await FindTargetUsagesAsync(certificateIds, CertificateReferenceTypes, ct).ConfigureAwait(false);

        usages.AddRange(await FindCertificateVariableUsagesAsync(certificateIds, ct).ConfigureAwait(false));

        return usages;
    }

    // Endpoint JSON differs per communication style but every style keeps its references in the same ResourceReferences list.
    private async Task<List<ResourceUsage>> FindTargetUsagesAsync(IReadOnlyCollection<int> ids, IReadOnlyCollection<EndpointResourceType> types, CancellationToken ct)
    {
        var machines = await repository.QueryNoTracking<Machine>().Select(m => new { m.Id, m.Name, m.Endpoint }).ToListAsync(ct).ConfigureAwait(false);

        return machines
            .SelectMany(m => ReadReferences(m.Endpoint).Where(r => types.Contains(r.Type) && ids.Contains(r.ResourceId)).Select(r => r.ResourceId).Distinct().Select(id => Usage(id, DeploymentTarget, m.Id, m.Name)))
            .ToList();
    }

    private async Task<List<ResourceUsage>> FindMachinePolicyUsagesAsync(IReadOnlyCollection<int> accountIds, CancellationToken ct)
    {
        var policies = await repository.QueryNoTracking<MachinePolicy>().Select(p => new { p.Id, p.Name, p.MachineUpdatePolicy }).ToListAsync(ct).ConfigureAwait(false);

        return policies
            .Select(p => new { p.Id, p.Name, AccountId = ReadTentacleUpdateAccountId(p.MachineUpdatePolicy) })
            .Where(p => p.AccountId.HasValue && accountIds.Contains(p.AccountId.Value))
            .Select(p => Usage(p.AccountId.Value, MachinePolicyKind, p.Id, p.Name))
            .ToList();
    }

    private async Task<List<ResourceUsage>> FindCertificateVariableUsagesAsync(IReadOnlyCollection<int> certificateIds, CancellationToken ct)
    {
        var values = certificateIds.Select(id => id.ToString()).ToList();

        var variables = await repository.QueryNoTracking<Variable>().Where(v => v.Type == VariableType.Certificate && values.Contains(v.Value))
            .Join(repository.QueryNoTracking<VariableSet>(), v => v.VariableSetId, s => s.Id, (v, s) => new { v.Id, v.Name, v.Value, SetId = s.Id, SetName = s.Name })
            .ToListAsync(ct).ConfigureAwait(false);

        var visible = await VisibleSetsAsync(variables.Select(v => v.SetId).ToHashSet(), ct).ConfigureAwait(false);

        return variables.Select(v => visible.Contains(v.SetId) ? Usage(int.Parse(v.Value), VariableKind, v.Id, $"{v.Name} (variable set {v.SetName})") : ResourceUsage.Hidden(int.Parse(v.Value))).Distinct().ToList();
    }

    private async Task<IReadOnlySet<int>> VisibleSetsAsync(IReadOnlySet<int> setIds, CancellationToken ct)
    {
        if (setIds.Count == 0 || !await scopeFilter.RestrictsAsync<VariableSet>(ct).ConfigureAwait(false)) return setIds;

        var visible = await scopeFilter.RestrictAsync(repository.QueryNoTracking<VariableSet>(s => setIds.Contains(s.Id)), ct).ConfigureAwait(false);

        return (await visible.Select(s => s.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
    }

    private static List<EndpointResourceReference> ReadReferences(string endpointJson) => EndpointVariableFactory.TryDeserialize<EndpointReferences>(endpointJson)?.ResourceReferences ?? new();

    // Read the one field directly: the policy stores its enums as names, which a plain deserialise of the whole DTO rejects.
    private static int? ReadTentacleUpdateAccountId(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var document = JsonDocument.Parse(json);

            var field = document.RootElement.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, nameof(MachineUpdatePolicyDto.TentacleUpdateAccountId), StringComparison.OrdinalIgnoreCase));

            return field.Value.ValueKind == JsonValueKind.Number ? field.Value.GetInt32() : null;
        }
        catch (JsonException) { return null; }
    }

    private static ResourceUsage Usage(int resourceId, string kind, int usedById, string usedByName) => new() { ResourceId = resourceId, UsedByKind = kind, UsedById = usedById, UsedByName = usedByName };

    private sealed class EndpointReferences
    {
        public List<EndpointResourceReference> ResourceReferences { get; set; }
    }
}
