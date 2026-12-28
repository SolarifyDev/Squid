using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.Core.Services.DeploymentExecution.Transport;

public interface IHealthCheckStrategy : IScopedDependency
{
    /// <param name="askAgent">The agent itself is asked, for whoever waits for what it says now; otherwise its answer of up to a minute ago will do.</param>
    Task<HealthCheckResult> CheckHealthAsync(Machine machine, MachineConnectivityPolicyDto connectivityPolicy, CancellationToken ct, MachineHealthCheckPolicyDto healthCheckPolicy = null, bool askAgent = false);
}

public record HealthCheckResult(bool Healthy, string Detail)
{
    /// <summary>The plain-language reason a failed check failed, when the strategy knows it (null otherwise). Not persisted.</summary>
    public string Cause { get; init; }
}
