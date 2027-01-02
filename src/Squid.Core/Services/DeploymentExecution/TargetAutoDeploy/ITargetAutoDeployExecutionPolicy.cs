using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Services.DeploymentExecution.TargetAutoDeploy;

public sealed record TargetAutoDeployExecutionScope(Func<Machine, Deployment, bool> IsEligibleMachine);

public interface ITargetAutoDeployExecutionPolicy : IScopedDependency
{
    Task<TargetAutoDeployExecutionScope> ResolveAsync(
        ServerTask task, Deployment deployment, CancellationToken ct);
}
