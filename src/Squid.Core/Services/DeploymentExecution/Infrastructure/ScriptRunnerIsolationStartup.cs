namespace Squid.Core.Services.DeploymentExecution.Infrastructure;

/// <summary>Decides at startup, and says once in the log, whether scripts that run on the server start as the unprivileged runner account; when they do, makes the server's configuration files owner-only.</summary>
public sealed class ScriptRunnerIsolationStartup : IStartable
{
    public void Start()
    {
        if (ScriptRunnerUser.Current == null) return;

        ScriptRunnerUser.HardenConfigurationFiles(AppContext.BaseDirectory);
    }
}
