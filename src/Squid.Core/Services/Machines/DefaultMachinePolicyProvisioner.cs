using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.Core.Services.Machines;

/// <summary>
/// Every space has exactly one default machine policy: the one its machines get when they name none. A space created through the API gets it
/// from <c>SpaceService</c>; the data seeder gives it to every space that has none at each start.
/// </summary>
public interface IDefaultMachinePolicyProvisioner : IScopedDependency
{
    /// <summary>Gives the space its default policy unless it has one. Safe to call again, and safe when two callers race.</summary>
    Task EnsureAsync(int spaceId, CancellationToken ct);

    /// <summary>
    /// Places policies stored without a space (zero or less) in the default space, then does <see cref="EnsureAsync"/> for every space.
    /// A spaceless policy keeps its default flag only when it is the first such default and the default space has none. Returns how many
    /// default policies it created.
    /// </summary>
    Task<int> EnsureForAllSpacesAsync(CancellationToken ct);
}

public sealed class DefaultMachinePolicyProvisioner(IRepository repository) : IDefaultMachinePolicyProvisioner
{
    public const string DefaultPolicyName = "Default Machine Policy";

    private const string DefaultPolicyDescription = "This policy is automatically applied to machines that are created when no policy is specified. Any other machine policies will inherit this policy's custom health check scripts unless they specify their own.";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new JsonStringEnumConverter() } };

    public Task EnsureAsync(int spaceId, CancellationToken ct) => InsertMissingAsync(spaceId, ct);

    public async Task<int> EnsureForAllSpacesAsync(CancellationToken ct)
    {
        await AdoptSpacelessPoliciesAsync(ct).ConfigureAwait(false);

        return await InsertMissingAsync(null, ct).ConfigureAwait(false);
    }

    /// <summary>The default policy of a space, as the provisioner stores it.</summary>
    public static MachinePolicy BuildDefaultPolicy(int spaceId)
    {
        return new MachinePolicy
        {
            SpaceId = spaceId,
            Name = DefaultPolicyName,
            Description = DefaultPolicyDescription,
            IsDefault = true,
            MachineHealthCheckPolicy = JsonSerializer.Serialize(new MachineHealthCheckPolicyDto(), JsonOptions),
            MachineConnectivityPolicy = JsonSerializer.Serialize(new MachineConnectivityPolicyDto(), JsonOptions),
            MachineCleanupPolicy = JsonSerializer.Serialize(new MachineCleanupPolicyDto(), JsonOptions),
            MachineUpdatePolicy = JsonSerializer.Serialize(new MachineUpdatePolicyDto(), JsonOptions),
            MachineRpcCallRetryPolicy = JsonSerializer.Serialize(new MachineRpcCallRetryPolicyDto(), JsonOptions),
        };
    }

    // The unique index on (space_id) for default policies is the arbiter: a default another caller inserted first makes this a no-op, not an error.
    private Task<int> InsertMissingAsync(int? spaceId, CancellationToken ct)
    {
        var p = BuildDefaultPolicy(0);

        return repository.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO machine_policy (space_id, name, description, is_default, machine_health_check_policy, machine_connectivity_policy, machine_cleanup_policy, machine_update_policy, machine_rpc_call_retry_policy)
            SELECT s.id, {p.Name}, {p.Description}, true, {p.MachineHealthCheckPolicy}, {p.MachineConnectivityPolicy}, {p.MachineCleanupPolicy}, {p.MachineUpdatePolicy}, {p.MachineRpcCallRetryPolicy}
            FROM space s
            WHERE ({spaceId}::integer IS NULL OR s.id = {spaceId}) AND NOT EXISTS (SELECT 1 FROM machine_policy d WHERE d.space_id = s.id AND d.is_default)
            ORDER BY s.id
            ON CONFLICT DO NOTHING
            """, ct);
    }

    private Task<int> AdoptSpacelessPoliciesAsync(CancellationToken ct)
    {
        return repository.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE machine_policy p
            SET space_id = target.id,
                is_default = p.is_default
                    AND p.id = (SELECT min(q.id) FROM machine_policy q WHERE q.space_id <= 0 AND q.is_default)
                    AND NOT EXISTS (SELECT 1 FROM machine_policy d WHERE d.space_id = target.id AND d.is_default)
            FROM (SELECT id FROM space WHERE is_default ORDER BY id LIMIT 1) target
            WHERE p.space_id <= 0
            """, ct);
    }
}
