using Squid.Core.Settings.Scripts;

namespace Squid.Core.Services.DeploymentExecution.Infrastructure;

/// <summary>
/// A script that ran as the unprivileged runner account and failed with a permission error may have needed root (a root-only path, the Docker socket). The one residual
/// way isolation can change a working script, so its output gets one line saying so and naming the setting that turns isolation off.
/// </summary>
public static class RunnerPermissionHint
{
    public static readonly string[] Signals = { "Permission denied", "EACCES", "Operation not permitted", "permission denied while trying to connect to the Docker daemon socket" };

    public static string Message => $"[Squid] This script ran as the unprivileged '{ScriptRunnerUser.UserName}' account, not as root, and its output reports a permission error. If it must act as root (write to a root-owned path, use the Docker socket), set {ScriptEnvironmentSetting.SectionName}:{nameof(ScriptEnvironmentSetting.RunAsRunnerUser)} to false.";

    public static bool Applies(bool ranAsRunner, int exitCode, IEnumerable<string> output)
    {
        if (!ranAsRunner || exitCode == 0) return false;

        return output.Any(line => line != null && Signals.Any(s => line.Contains(s, StringComparison.OrdinalIgnoreCase)));
    }
}
