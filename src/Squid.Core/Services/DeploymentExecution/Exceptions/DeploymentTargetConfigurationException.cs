namespace Squid.Core.Services.DeploymentExecution.Exceptions;

/// <summary>
/// A deployment target is configured in a way that can never connect (a referenced account or
/// certificate is gone, no authentication is selected, ...). The message names the target and
/// what the operator has to change, so callers surface it verbatim instead of wrapping it.
/// </summary>
public abstract class DeploymentTargetConfigurationException : InvalidOperationException
{
    public string TargetName { get; }

    protected DeploymentTargetConfigurationException(string targetName, string message) : base(message)
    {
        TargetName = targetName;
    }
}
