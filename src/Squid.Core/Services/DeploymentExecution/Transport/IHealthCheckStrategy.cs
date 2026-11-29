using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.Core.Services.DeploymentExecution.Transport;

public interface IHealthCheckStrategy : IScopedDependency
{
    Task<HealthCheckResult> CheckHealthAsync(Machine machine, MachineConnectivityPolicyDto connectivityPolicy, CancellationToken ct, MachineHealthCheckPolicyDto healthCheckPolicy = null);
}

public record HealthCheckResult(bool Healthy, string Detail)
{
    /// <summary>The plain-language reason a failed check failed, when the strategy knows it (null otherwise). Not persisted.</summary>
    public string Cause { get; init; }
}
