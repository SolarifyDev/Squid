namespace Squid.Core.Services.DeploymentExecution.Exceptions;

public class KubernetesAuthenticationNotConfiguredException : DeploymentTargetConfigurationException
{
    public KubernetesAuthenticationNotConfiguredException(string targetName) : base(targetName, $"Kubernetes target '{targetName}' has no authentication configured: no account, no client certificate and no Pod Service Account is selected, so Squid would connect anonymously. Edit the target and choose how Squid authenticates to the cluster.")
    {
    }
}
