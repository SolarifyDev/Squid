using Squid.Core.Services.DeploymentExecution.Script;

namespace Squid.Core.Services.DeploymentExecution.Transport;

public interface IExecutionStrategy : IScopedDependency
{
    // Probe only: the request carries identity and observation settings but no script. Null means a fresh dispatch is needed.
    Task<ScriptExecutionResult> TryReattachScriptAsync(ScriptExecutionRequest request, CancellationToken ct)
        => Task.FromResult<ScriptExecutionResult>(null);

    Task<ScriptExecutionResult> ExecuteScriptAsync(
        ScriptExecutionRequest request, CancellationToken ct);
}
