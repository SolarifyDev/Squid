using System.Diagnostics;
using System.Runtime.Versioning;

namespace Squid.Tentacle.ServiceHost;

/// <summary>
/// Windows Services backend driven by <c>sc.exe</c>. Mirrors the
/// shape of <see cref="SystemdServiceHost"/> (pure-function argv builders for
/// testability, single shell-out helper for invocation, exit-code passthrough).
/// </summary>
/// <remarks>
/// <para><b>Why <c>sc.exe</c> and not <c>System.ServiceProcess.ServiceController</c></b>:
/// <c>ServiceController</c> requires the <c>System.ServiceProcess.ServiceController</c>
/// NuGet (Windows-only) and only exposes Start/Stop/Status — service install
/// still has to shell to <c>sc.exe</c>. Going through one tool for every
/// operation keeps the dependency graph simple, matches the well-documented
/// Octopus Tentacle pattern, and means operators see the SAME error messages
/// they'd see invoking <c>sc.exe</c> directly.</para>
///
/// <para><b>Default service identity</b>: <c>obj= LocalSystem</c> is what
/// <c>sc create</c> uses without an explicit <c>obj=</c> argument; specifying
/// it explicitly here makes the contract visible in the audit trail. Custom
/// users (non-empty <c>RunAsUser</c>) require an LSA <c>SeServiceLogonRight</c>
/// grant + a <c>password=</c> arg — scope is LocalSystem only;
///  will add the LSA-grant + WMI <c>Win32_Service.Change</c>
/// dance for operator <c>--username</c>/<c>--password</c> input.</para>
///
/// <para><b>Already-installed handling</b>: <c>sc create</c> returns 1073
/// ("specified service already exists") if the service is registered. We
/// surface this as a clear error message rather than silently overwriting —
/// the operator should explicitly <c>service uninstall</c> first. (Linux
/// systemd overwrites the unit file silently; Windows is more conservative
/// because deleting a service mid-flight while it has handles open can leave
/// it "marked for deletion" until reboot.)</para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class WindowsServiceHost : IServiceHost
{
    /// <summary>Default identity when <see cref="ServiceInstallRequest.RunAsUser"/>
    /// is empty. Pinned per Rule 8 — air-gapped operators may rely on the
    /// literal in audit logs / SCM dumps.</summary>
    public const string DefaultServiceUser = "LocalSystem";

    /// <summary>The Windows service-control tool. Always present at
    /// <c>%SystemRoot%\System32\sc.exe</c>; using bare <c>"sc.exe"</c> resolves
    /// via PATH.</summary>
    public const string ScExeFileName = "sc.exe";

    /// <summary>default number of <c>restart</c> entries written to <c>sc failure actions=</c>.
    /// This is NOT a cap: when a service fails more times than there are entries, the SCM repeats
    /// the LAST action (<c>SERVICE_FAILURE_ACTIONS</c> remarks), so a Windows agent that keeps failing
    /// is restarted every <see cref="DefaultRestartDelayMs"/> indefinitely. Unlike
    /// <see cref="SystemdServiceHost"/>'s <c>StartLimitBurst=3</c>, Windows never gives up, so an
    /// agent comes back on its own once the cause clears. Pinned per Rule 8.</summary>
    public const int DefaultRestartCount = 3;

    /// <summary>default delay between restart attempts, in
    /// milliseconds. 10_000 ms = 10s; mirrors <see cref="SystemdServiceHost"/>'s
    /// <c>RestartSec=10</c>. Operators on mixed Linux/Windows fleets see the
    /// SAME restart cadence on either platform. Pinned per Rule 8.</summary>
    public const int DefaultRestartDelayMs = 10_000;

    /// <summary>default seconds without a failure after which the SCM resets
    /// its failure counter. 86_400 s = 24h, the common Windows convention. Every
    /// configured action is <c>restart</c>, so the counter only changes the
    /// "It has done this N time(s)" number in System-log event 7031, not whether
    /// the SCM restarts. Pinned per Rule 8.</summary>
    public const int DefaultResetSeconds = 86_400;

    public string DisplayName => "Windows Service Manager";

    public bool IsSupported => OperatingSystem.IsWindows();

    public int Install(ServiceInstallRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ServiceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExecStart);

        // Validate the binary exists before registering a service that the SCM
        // would repeatedly fail to start with cryptic 1053 ("did not respond
        // in a timely fashion") or 193 (not a valid Win32 application) errors.
        if (!File.Exists(request.ExecStart))
        {
            Console.Error.WriteLine($"Error: binary not found at {request.ExecStart}");
            Console.Error.WriteLine("  Was the Tentacle installed? Check the install path or rerun the installer.");
            return 1;
        }

        var createArgs = BuildScCreateArgs(request);
        var createExit = Sc(createArgs);

        if (createExit != 0)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine($"Service '{request.ServiceName}' creation failed (sc.exe exit {createExit}).");

            // 1073 = "specified service already exists" — most common operator slip.
            if (createExit == 1073)
                Console.Error.WriteLine("  Service already exists. Run 'squid-tentacle service uninstall' first.");

            return createExit;
        }

        Console.WriteLine($"Created Windows service '{request.ServiceName}'.");

        // apply restart-on-failure policy BEFORE first start so
        // the SCM has the policy active from boot 1. Same 10s cadence as systemd's
        // "Restart=on-failure / RestartSec=10", but with no give-up limit: the SCM
        // repeats the last restart action for every further failure.
        //
        // Soft-fail rationale: the service is already created. If `sc failure`
        // somehow fails (e.g. stripped Windows Server Core variant where the
        // verb is restricted, locked-down SCM ACL on a domain-joined host),
        // aborting the install would leave a half-configured service. A
        // warning + continue is better — operator sees the warning, can run
        // `sc failure squid-tentacle reset= 86400 actions= restart/10000/restart/10000/restart/10000`
        // manually post-install. The service still runs without restart
        // policy, matching behaviour.
        var failureExit = Sc(BuildScFailureArgs(request.ServiceName));

        if (failureExit != 0)
        {
            Console.Error.WriteLine($"Warning: failed to configure restart-on-failure policy for '{request.ServiceName}' (sc.exe failure exit {failureExit}).");
            Console.Error.WriteLine("  Service was created and will start, but it WILL NOT auto-restart on crash until you run:");
            Console.Error.WriteLine($"  sc failure {request.ServiceName} reset= {DefaultResetSeconds} actions= restart/{DefaultRestartDelayMs}/restart/{DefaultRestartDelayMs}/restart/{DefaultRestartDelayMs}");
        }

        // `sc failure` actions only fire when the process CRASHES unless the failure-actions
        // flag is also set. A fatal agent error is caught and reported as a clean
        // SERVICE_STOPPED carrying a non-zero exit code (see TentacleScmHostedService); SCM
        // treats that as a failure ONLY with this flag. Same soft-fail rationale as above.
        var failureFlagExit = Sc(BuildScFailureFlagArgs(request.ServiceName));

        if (failureFlagExit != 0)
        {
            Console.Error.WriteLine($"Warning: failed to enable restart-on-non-crash-failure for '{request.ServiceName}' (sc.exe failureflag exit {failureFlagExit}).");
            Console.Error.WriteLine("  A fatal agent error will NOT trigger an automatic restart until you run:");
            Console.Error.WriteLine($"  sc failureflag {request.ServiceName} 1");
        }

        // sc create doesn't auto-start; mirror systemd's "create + enable + start"
        // by running sc start so 'service install' is one-shot.
        var startExit = Sc(BuildScStartArgs(request.ServiceName));

        if (startExit != 0)
        {
            Console.Error.WriteLine($"Service '{request.ServiceName}' created but failed to start (sc.exe exit {startExit}).");
            Console.Error.WriteLine($"  Check Event Viewer → Windows Logs → System for SCM errors,");
            Console.Error.WriteLine($"  or run 'squid-tentacle service status' for the SCM state.");
            return startExit;
        }

        Console.WriteLine($"Service '{request.ServiceName}' installed and started.");
        Console.WriteLine($"  Status:  sc query {request.ServiceName}");
        Console.WriteLine($"  Stop:    sc stop {request.ServiceName}");
        return 0;
    }

    public int Uninstall(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        // Best-effort stop — ignore exit code (service may already be stopped,
        // or may not exist). 'sc delete' will report the real verdict.
        Sc(BuildScStopArgs(serviceName));

        var deleteExit = Sc(BuildScDeleteArgs(serviceName));

        if (deleteExit == 0)
        {
            Console.WriteLine($"Service '{serviceName}' uninstalled.");
            return 0;
        }

        Console.Error.WriteLine($"Service '{serviceName}' uninstall failed (sc.exe exit {deleteExit}).");

        // 1060 = "specified service does not exist" — already gone, treat as success.
        if (deleteExit == 1060)
        {
            Console.WriteLine($"  (Service '{serviceName}' was not registered; nothing to remove.)");
            return 0;
        }

        return deleteExit;
    }

    public int Start(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        return Sc(BuildScStartArgs(serviceName));
    }

    public int Stop(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        return Sc(BuildScStopArgs(serviceName));
    }

    public int Status(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        return Sc(BuildScQueryArgs(serviceName));
    }

    // ── Pure-function argv builders (cross-platform testable) ──────────────────

    /// <summary>
    /// Builds the argv for <c>sc.exe create</c>. Pure function — every output
    /// is deterministic from the request; pinned by tests so any drift in the
    /// SCM contract (e.g., dropped <c>start= auto</c>) is compile/test-time
    /// visible.
    /// </summary>
    /// <remarks>
    /// <para><b>sc.exe argv quirk</b>: each option is a single argv element of
    /// the form <c>"key= value"</c> with a MANDATORY space after <c>=</c>.
    /// Dropping the space ("key=value") makes sc.exe parse it as a positional
    /// argument and the create silently fails with a confusing usage error.</para>
    ///
    /// <para><b>binPath wrapping</b>: the exe path is wrapped in escaped
    /// double quotes (<c>"\"…\""</c>) so paths with spaces (<c>C:\Program Files\…</c>)
    /// survive sc.exe's value parser. Args are appended unquoted — they're
    /// already split by space when the SCM launches the process.</para>
    ///
    /// <para><b>WorkingDirectory intentionally ignored on Windows</b>: sc.exe
    /// has NO <c>WorkingDirectory=</c> option — a Windows service's cwd
    /// defaults to <c>%SystemRoot%\System32</c> and can only be customised via
    /// registry poke at <c>HKLM\System\CurrentControlSet\Services\&lt;name&gt;</c>
    /// (not exposed via <c>sc create</c>). The Squid Tentacle binary uses
    /// <c>Environment.ProcessPath</c> + absolute paths internally so a
    /// non-bin-relative cwd is functionally fine; the silent divergence from
    /// the systemd path's <c>WorkingDirectory=</c> directive is therefore
    /// non-functional.  may add a registry step if a future
    /// Tentacle code path ever needs a relative-path lookup.</para>
    /// </remarks>
    internal static string[] BuildScCreateArgs(ServiceInstallRequest request)
    {
        var execArgsTail = request.ExecArgs is { Length: > 0 }
            ? " " + string.Join(" ", request.ExecArgs)
            : string.Empty;

        var binPathValue = $"\"{request.ExecStart}\"{execArgsTail}";

        var displayName = string.IsNullOrWhiteSpace(request.Description)
            ? request.ServiceName
            : request.Description;

        var runAsUser = string.IsNullOrEmpty(request.RunAsUser)
            ? DefaultServiceUser
            : request.RunAsUser;

        // sc.exe expects each `key=` and its value as TWO SEPARATE argv tokens.
        // Microsoft docs show the COMMAND-LINE form `binPath= "value"` (one space-
        // separated token + one quoted-value token), but when a host packs both
        // into ONE ProcessStartInfo.ArgumentList element, .NET escapes the whole
        // thing as a single quoted argv → sc.exe receives `binPath= "value"` as
        // one token and bails with "Invalid <next-key>= field" on the FOLLOWING
        // option (because its parser is now mis-aligned). Splitting key/value
        // produces the wire shape sc.exe actually parses correctly.
        // Pinned by tests/Squid.WindowsUpgradeE2ETests/Infrastructure/WindowsServiceFixture
        // E2E (real sc.exe on windows-latest) — 1.6.2's fixture-shape was the same as
        // production's; both fail identically without this fix.
        return new[]
        {
            "create",
            request.ServiceName,
            "binPath=", binPathValue,
            "DisplayName=", displayName,
            "start=", "auto",
            "obj=", runAsUser
        };
    }

    /// <summary>
    /// builds the argv for <c>sc.exe failure</c> with default
    /// restart policy: restart 10s after every failure, indefinitely (see
    /// <see cref="DefaultRestartCount"/>), using the defaults pinned by Rule 8.
    /// </summary>
    internal static string[] BuildScFailureArgs(string serviceName)
        => BuildScFailureArgs(serviceName, DefaultRestartCount, DefaultRestartDelayMs, DefaultResetSeconds);

    /// <summary>
    /// builds the argv for <c>sc.exe failure</c> with explicit
    /// restart policy values. Pure function, deterministic; pinned by tests.
    /// </summary>
    /// <remarks>
    /// <para><b>sc failure argv shape</b>: <c>failure &lt;name&gt; reset= &lt;seconds&gt; actions= restart/&lt;ms&gt;/restart/&lt;ms&gt;/...</c>.
    /// The Nth failure runs the Nth <c>actions=</c> entry; once the list is
    /// exhausted the SCM repeats the LAST entry for every further failure until
    /// <c>reset=</c> seconds pass without one. Same mandatory single space after
    /// <c>=</c> as <c>sc create</c> — drop it and sc.exe parses the option
    /// as a positional arg → confusing usage error at runtime.</para>
    ///
    /// <para><b>Why not per-action delays</b>: sc failure doesn't support
    /// distinct delays per attempt (no equivalent of systemd's
    /// <c>RestartSteps</c> backoff).  ships a fixed delay matching
    /// systemd's <c>RestartSec=10</c>; if a future operator needs backoff,
    /// they can override the per-call args via a env-var
    /// gate (Rule 8 escape hatch).</para>
    /// </remarks>
    internal static string[] BuildScFailureArgs(string serviceName, int restartCount, int restartDelayMs, int resetSeconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ArgumentOutOfRangeException.ThrowIfLessThan(restartCount, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(restartDelayMs);
        ArgumentOutOfRangeException.ThrowIfNegative(resetSeconds);

        var actionTokens = new string[restartCount * 2];

        for (var i = 0; i < restartCount; i++)
        {
            actionTokens[i * 2] = "restart";
            actionTokens[i * 2 + 1] = restartDelayMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var actionsValue = string.Join('/', actionTokens);

        // Same key/value-split argv shape as BuildScCreateArgs — see the
        // comment there for why packing `key= value` into one argv breaks sc.exe.
        return new[]
        {
            "failure",
            serviceName,
            "reset=", resetSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "actions=", actionsValue
        };
    }

    /// <summary>
    /// Builds the argv for <c>sc.exe failureflag &lt;name&gt; 1</c> — sets
    /// <c>SERVICE_FAILURE_ACTIONS_FLAG</c> so the <c>sc failure</c> actions also run when the
    /// service stops itself with a non-zero exit code (not only when the process crashes).
    /// Without it a fatal-but-graceful agent exit leaves the service stopped forever.
    /// </summary>
    internal static string[] BuildScFailureFlagArgs(string serviceName, bool enabled = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        return new[] { "failureflag", serviceName, enabled ? "1" : "0" };
    }

    /// <summary>
    /// Sets the failure-actions flag. Shared by <see cref="Install"/> (always on) and
    /// <see cref="ScmRecoveryReassertion"/>, which puts back the value an interrupted upgrade had suspended.
    /// </summary>
    internal static int SetFailureFlag(string serviceName, bool enabled) => Sc(BuildScFailureFlagArgs(serviceName, enabled));

    internal static string[] BuildScDeleteArgs(string serviceName)
        => new[] { "delete", serviceName };

    internal static string[] BuildScStartArgs(string serviceName)
        => new[] { "start", serviceName };

    internal static string[] BuildScStopArgs(string serviceName)
        => new[] { "stop", serviceName };

    internal static string[] BuildScQueryArgs(string serviceName)
        => new[] { "query", serviceName };

    // ── Shell-out helper ───────────────────────────────────────────────────────

    /// <summary>
    /// Invoke <c>sc.exe</c> with the given argv, stream stdout/stderr to the
    /// caller's console, and return the exit code. Mirrors
    /// <see cref="SystemdServiceHost"/>'s <c>Systemctl</c> helper.
    /// </summary>
    private static int Sc(string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(ScExeFileName)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi);

            if (process == null)
            {
                Console.Error.WriteLine($"Failed to start {ScExeFileName} (Process.Start returned null).");
                return 1;
            }

            return WaitBounded(process, ScTimeout);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to run sc.exe {string.Join(' ', args)}: {ex.Message}");
            return 1;
        }
    }

    internal static readonly TimeSpan ScTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Waits for an already-started process with redirected output under a hard bound. Output is drained concurrently
    /// (a full pipe would stall the child) and the wait never depends on the child closing its streams: on timeout the
    /// process tree is killed and 1 is returned.
    /// </summary>
    internal static int WaitBounded(Process process, TimeSpan timeout)
    {
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(timeout))
        {
            TryKill(process);
            Console.Error.WriteLine($"{ScExeFileName} did not exit within {timeout.TotalSeconds:0.#}s; killed it.");
            return 1;
        }

        Task.WaitAll(new Task[] { stdoutTask, stderrTask }, TimeSpan.FromSeconds(5));

        if (stdoutTask.IsCompletedSuccessfully && !string.IsNullOrWhiteSpace(stdoutTask.Result)) Console.Write(stdoutTask.Result);
        if (stderrTask.IsCompletedSuccessfully && !string.IsNullOrWhiteSpace(stderrTask.Result)) Console.Error.Write(stderrTask.Result);

        return process.ExitCode;
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
    }
}
