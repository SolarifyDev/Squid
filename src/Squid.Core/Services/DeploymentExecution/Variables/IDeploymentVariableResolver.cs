using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.Core.Services.DeploymentExecution.Variables;

public interface IDeploymentVariableResolver : IScopedDependency
{
    Task<List<VariableDto>> ResolveVariablesAsync(int deploymentId, CancellationToken cancellationToken);

    Task<List<VariableDto>> ResolveRunbookVariablesAsync(Project project, Runbook runbook, CancellationToken cancellationToken = default)
        => Task.FromResult(new List<VariableDto>());
}
