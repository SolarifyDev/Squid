namespace Squid.Core.Services.DeploymentExecution.Infrastructure;

/// <summary>Decides at startup, and says once in the log, whether scripts that run on the server start as the unprivileged runner account; the decision itself makes the server's configuration files owner-only (<see cref="ScriptRunnerUser"/>), also when it only succeeds on a later retry.</summary>
public sealed class ScriptRunnerIsolationStartup : IStartable
{
    public void Start()
    {
        _ = ScriptRunnerUser.Current;
    }
}
