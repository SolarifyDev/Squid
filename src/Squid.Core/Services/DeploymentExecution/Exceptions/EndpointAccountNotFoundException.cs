namespace Squid.Core.Services.DeploymentExecution.Exceptions;

public class EndpointAccountNotFoundException : DeploymentTargetConfigurationException
{
    public int AccountId { get; }

    public EndpointAccountNotFoundException(string targetName, int accountId) : base(targetName, $"Deployment target '{targetName}' uses account {accountId}, but that account no longer exists. Edit the target and select an existing account.")
    {
        AccountId = accountId;
    }
}
