using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

public class KubernetesApiHealthCheckStrategy : IHealthCheckStrategy
{
    // `kubectl version` only reads /version, which most clusters serve to anonymous users, so a
    // target with no or broken credentials looked healthy. API discovery (/api) is granted to
    // system:authenticated only, so this probe fails unless the cluster accepted the credentials.
    internal const string HealthCheckScript = """
                                              #!/bin/bash
                                              set -e
                                              echo "Health check started (KubernetesApi)"
                                              HEALTH_KUBECTL="${KUBECTL_EXE:-kubectl}"
                                              if ! PROBE_OUTPUT="$("$HEALTH_KUBECTL" get --raw /api 2>&1)"; then
                                                  echo "$PROBE_OUTPUT" >&2
                                                  exit 1
                                              fi
                                              WHOAMI="$("$HEALTH_KUBECTL" auth whoami -o jsonpath='{.status.userInfo.username}' 2>/dev/null || true)"
                                              if [ -n "$WHOAMI" ]; then echo "Authenticated as: $WHOAMI"; fi
                                              echo "Health check completed"
                                              """;

    private readonly ITargetScriptRunner _scriptRunner;

    public KubernetesApiHealthCheckStrategy(ITargetScriptRunner scriptRunner)
    {
        _scriptRunner = scriptRunner;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(Machine machine, MachineConnectivityPolicyDto connectivityPolicy, CancellationToken ct, MachineHealthCheckPolicyDto healthCheckPolicy = null)
    {
        var endpoint = EndpointVariableFactory.TryDeserialize<KubernetesApiEndpointDto>(machine.Endpoint);

        if (endpoint == null)
            return new HealthCheckResult(false, "Failed to parse endpoint JSON");

        if (string.IsNullOrEmpty(endpoint.ClusterUrl) && !ProviderSuppliesClusterUrl(endpoint))
            return new HealthCheckResult(false, $"Kubernetes target '{machine.Name}' has no Cluster URL (ClusterUrl is empty). Edit the target and enter the Kubernetes API server URL.");

        try
        {
            var result = await _scriptRunner.RunAsync(machine, HealthCheckScript, ScriptSyntax.Bash, ct).ConfigureAwait(false);

            return result.Success ? new HealthCheckResult(true, $"Health check passed (exit code {result.ExitCode}): {string.Join("\n", result.LogLines ?? new())}") : BuildFailure(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (DeploymentTargetConfigurationException ex)
        {
            return new HealthCheckResult(false, ex.Message);
        }
        catch (Exception ex)
        {
            return new HealthCheckResult(false, $"Health check error: {ex.Message}");
        }
    }

    // `az aks get-credentials` / `gcloud container clusters get-credentials` write the server URL themselves.
    private static bool ProviderSuppliesClusterUrl(KubernetesApiEndpointDto endpoint) => endpoint.ProviderType is KubernetesApiEndpointProviderType.AzureAks or KubernetesApiEndpointProviderType.GcpGke;

    internal static HealthCheckResult BuildFailure(ScriptExecutionResult result)
    {
        var raw = $"Health check failed (exit code {result.ExitCode}): {result.BuildErrorSummary()}";
        var cause = KubernetesConnectionFailureClassifier.Classify((result.LogLines ?? new()).Concat(result.StderrLines ?? new()));

        return new HealthCheckResult(false, cause == null ? raw : $"{cause}\n\n{raw}");
    }
}
