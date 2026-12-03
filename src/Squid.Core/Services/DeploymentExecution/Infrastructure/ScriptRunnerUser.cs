using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Squid.Core.Services.DeploymentExecution.Infrastructure;

/// <summary>The unprivileged account a server-local script starts as (<see cref="ScriptRunnerUser.UserName"/>): id, group and home directory from the system's account database.</summary>
public sealed record RunnerIdentity(string UserName, uint Uid, uint Gid, string Home);

/// <summary>
/// Scripts that run on the server start as an unprivileged user, not as the server's own (root) account, so they cannot read the server's environment
/// (<c>/proc/&lt;pid&gt;/environ</c>) or its secret files. The switch is made only when it is safe: the server is root on Linux, the account exists, and a probe started as that
/// account can write its home and enter every directory on PATH (so the tools the server finds, kubectl, helm, aws, pwsh, dotnet-script, can be run). Otherwise
/// scripts run exactly as they always did and one warning says why. Decided once per process.
/// <para>
/// What this does NOT isolate, by design: every server-local script runs as the same account, so concurrent scripts can read each other's <c>/proc/&lt;pid&gt;/environ</c> and
/// work directories (a per-script account would need a pool of accounts the image does not have). Secrets are therefore kept out of argv and files where a tool allows
/// it (see <c>CalamariPayload.PasswordEnvironment</c>), but a secret one script holds is visible to another running at the same time. And a Kubernetes service-account token
/// mounted into the pod stays readable by the runner, because the UsePodServiceAccount auth mode needs it to talk to the cluster.
/// </para>
/// </summary>
public static class ScriptRunnerUser
{
    public const string UserName = "squid-runner";

    private static readonly DecisionCache Cache = NewCache(Detect, () => DateTime.UtcNow, AppContext.BaseDirectory);

    /// <summary>How long a failed probe keeps scripts on the server's own account before the account is probed again.</summary>
    public static readonly TimeSpan ProbeRetryInterval = TimeSpan.FromMinutes(1);

    /// <summary>The account scripts start as, or null when they start as the server's own account.</summary>
    public static RunnerIdentity Current => Cache.Get();

    private static Decision Detect()
    {
        var decision = Decide(OperatingSystem.IsLinux(), OperatingSystem.IsLinux() && Libc.geteuid() == 0, ReadPasswd(), ProbeRunner);

        Report(decision);

        return decision;
    }

    /// <summary>The production cache: the first decision that yields an identity, at startup or after a failed first probe recovers, also makes the configuration files in <paramref name="configurationDirectory"/> owner-only.</summary>
    internal static DecisionCache NewCache(Func<Decision> decide, Func<DateTime> now, string configurationDirectory)
        => new(decide, now, ProbeRetryInterval, _ => HardenConfigurationFilesSafely(configurationDirectory));

    private static void HardenConfigurationFilesSafely(string directory)
    {
        try { HardenConfigurationFiles(directory); }
        catch (Exception ex) { Log.Warning(ex, "Could not make the configuration files in {Directory} owner-only", directory); }
    }

    /// <summary>What the system looks like does not change while the server runs, so a decision is made once. A failed probe is the exception: it may have been a blip (a slow start under load), and keeping isolation off until restart would be silent, so it is retried after <see cref="ProbeRetryInterval"/>.</summary>
    internal sealed class DecisionCache(Func<Decision> decide, Func<DateTime> now, TimeSpan retryAfter, Action<RunnerIdentity> onIdentity = null)
    {
        private readonly object _lock = new();
        private Decision _decision;
        private DateTime _retryAt;

        public RunnerIdentity Get()
        {
            lock (_lock)
            {
                if (_decision == null || (_decision.Retry && now() >= _retryAt))
                {
                    _decision = decide();
                    _retryAt = now() + retryAfter;

                    if (_decision.Identity != null) onIdentity?.Invoke(_decision.Identity);
                }

                return _decision.Identity;
            }
        }
    }

    public sealed record Decision(RunnerIdentity Identity, string Reason, bool Warn, bool Retry = false);

    /// <summary>The pure decision, with the system's facts passed in. <paramref name="probe"/> returns null when the account can run what scripts need, otherwise what it cannot do.</summary>
    internal static Decision Decide(bool linux, bool root, string passwd, Func<RunnerIdentity, string> probe)
    {
        if (!linux) return new Decision(null, "not Linux", false);
        if (!root) return new Decision(null, "the server is not root, so scripts already run unprivileged", false);

        var identity = FindAccount(passwd, UserName);

        if (identity == null)
            return new Decision(null, $"the account '{UserName}' does not exist in this image (a custom image?), so scripts run as the server's own user", true);

        var failure = probe(identity);

        return failure == null ? new Decision(identity, $"scripts run as '{UserName}'", false) : new Decision(null, $"'{UserName}' cannot run what scripts need ({failure}), so scripts run as the server's own user", true, Retry: true);
    }

    internal static RunnerIdentity FindAccount(string passwd, string userName)
    {
        foreach (var line in (passwd ?? string.Empty).Split('\n'))
        {
            var fields = line.Split(':');

            if (fields.Length < 6 || fields[0] != userName) continue;
            if (!uint.TryParse(fields[2], out var uid) || !uint.TryParse(fields[3], out var gid) || uid == 0) return null;

            return new RunnerIdentity(userName, uid, gid, fields[5]);
        }

        return null;
    }

    private static string ReadPasswd()
    {
        try { return File.Exists("/etc/passwd") ? File.ReadAllText("/etc/passwd") : string.Empty; }
        catch (IOException) { return string.Empty; }
    }

    // Started as the account itself: it must own a writable HOME and be able to enter every directory on PATH, or a tool the server finds there would fail for it.
    private const string ProbeScript = "[ -w \"$HOME\" ] || { echo \"cannot write its home $HOME\"; exit 3; }; IFS=:; for d in $PATH; do if [ -d \"$d\" ] && [ ! -x \"$d\" ]; then echo \"cannot enter $d on PATH\"; exit 4; fi; done; exit 0";

    private static string ProbeRunner(RunnerIdentity identity)
    {
        try
        {
            var psi = new ProcessStartInfo("/bin/sh") { UserName = identity.UserName, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = "/" };

            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(ProbeScript);
            psi.Environment["HOME"] = identity.Home;

            using var process = Process.Start(psi)!;
            var output = process.StandardOutput.ReadToEnd().Trim();

            if (!process.WaitForExit(15000)) { process.Kill(true); return "the probe timed out"; }

            return process.ExitCode == 0 ? null : (output.Length > 0 ? output : $"the probe exited with {process.ExitCode}");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException or IOException)
        {
            return $"it could not be started: {ex.Message}";
        }
    }

    private static void Report(Decision decision)
    {
        if (decision.Identity != null)
            Log.Information("Script isolation is on: {Reason}; they cannot read the server's environment or secret files", decision.Reason);
        else if (decision.Warn)
            Log.Warning("Script isolation is OFF: {Reason}. Scripts can read the server's environment and secret files", decision.Reason);
        else
            Log.Information("Script isolation switch not needed: {Reason}", decision.Reason);
    }

    /// <summary>Hands <paramref name="path"/> and everything under it to <paramref name="identity"/> (links are re-owned, never followed), so the script can use its work directory.</summary>
    public static void Chown(string path, RunnerIdentity identity)
    {
        Libc.lchown(path, identity.Uid, identity.Gid);

        if (!Directory.Exists(path) || new DirectoryInfo(path).LinkTarget != null) return;

        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
                Chown(entry, identity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not hand all of {Path} to {User}", path, identity.UserName);
        }
    }

    /// <summary>Removes group and other access from the server's configuration files, so a script running as another account cannot read them. Only done when isolation is on.</summary>
    public static void HardenConfigurationFiles(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "appsettings*.json"))
        {
            try
            {
                var mode = File.GetUnixFileMode(file);

                if ((mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
                    File.SetUnixFileMode(file, mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Could not make {File} owner-only", file);
            }
        }
    }

    private static class Libc
    {
        [DllImport("libc", SetLastError = true)]
        public static extern uint geteuid();

        [DllImport("libc", SetLastError = true)]
        public static extern int lchown([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint owner, uint group);
    }
}
