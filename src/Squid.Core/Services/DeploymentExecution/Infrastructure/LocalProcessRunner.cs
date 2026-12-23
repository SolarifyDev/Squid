using System.Diagnostics;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Settings.Scripts;
using Squid.Message.Constants;

namespace Squid.Core.Services.DeploymentExecution.Infrastructure;

public sealed class LocalProcessRunner : ILocalProcessRunner
{
    private readonly ScriptEnvironmentPolicy _environmentPolicy;
    private readonly Func<RunnerIdentity> _runnerIdentity;

    public LocalProcessRunner(ScriptEnvironmentSetting environmentSetting = null) : this(environmentSetting, () => ScriptRunnerUser.Current)
    {
    }

    internal LocalProcessRunner(ScriptEnvironmentSetting environmentSetting, Func<RunnerIdentity> runnerIdentity)
    {
        _environmentPolicy = new ScriptEnvironmentPolicy(environmentSetting);
        _runnerIdentity = environmentSetting is { RunAsRunnerUser: false } ? () => null : runnerIdentity;
    }

    public async Task<ScriptExecutionResult> RunAsync(
        string executable, string arguments, string workDir, CancellationToken ct, TimeSpan? timeout = null, SensitiveValueMasker masker = null, Dictionary<string, string> environmentVariables = null, ScriptOutputSink outputSink = null)
    {
        using var live = new LiveScriptOutput(outputSink, ct);
        var logLines = new List<string>();
        var stderrLines = new List<string>();
        var outputLines = new List<ScriptOutputLine>();
        var logLock = new object();

        var psi = new ProcessStartInfo
        {
            FileName = executable,
            Arguments = arguments,
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        ApplyEnvironment(psi, environmentVariables);
        var ranAsRunner = ApplyRunnerUser(psi, workDir, environmentVariables);

        using var process = new Process { StartInfo = psi };

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;

            lock (logLock)
            {
                logLines.Add(e.Data);
                outputLines.Add(new ScriptOutputLine(e.Data, IsStdErr: false));
            }
            live.Add(e.Data, isStdErr: false);
            Log.Information("[Deploy:stdout] {Line}", masker?.Mask(e.Data) ?? e.Data);
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;

            lock (logLock)
            {
                logLines.Add(e.Data);
                stderrLines.Add(e.Data);
                outputLines.Add(new ScriptOutputLine(e.Data, IsStdErr: true));
            }

            live.Add(e.Data, isStdErr: true);

            Log.Warning("[Deploy:stderr] {Line}", masker?.Mask(e.Data) ?? e.Data);
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = timeout.HasValue ? new CancellationTokenSource(timeout.Value) : null;
        using var linkedCts = timeoutCts != null ? CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token) : null;
        var effectiveCt = linkedCts?.Token ?? ct;

        try
        {
            await process.WaitForExitAsync(effectiveCt).ConfigureAwait(false);
            process.WaitForExit(); // Flush async output/error readers
        }
        catch (OperationCanceledException) when (timeoutCts is { IsCancellationRequested: true } && !ct.IsCancellationRequested)
        {
            TryKillProcess(process);
            try { process.CancelOutputRead(); } catch { }
            try { process.CancelErrorRead(); } catch { }
            Log.Warning("[Deploy] Local process timed out after {Timeout}", timeout!.Value);

            List<string> logSnapshot;
            List<string> stderrSnapshot;
            List<ScriptOutputLine> outputSnapshot;
            lock (logLock)
            {
                logSnapshot = logLines.ToList();
                stderrSnapshot = stderrLines.ToList();
                outputSnapshot = outputLines.ToList();
            }

            var streamedOnTimeout = await live.EndAsync().ConfigureAwait(false);

            return new ScriptExecutionResult
            {
                Success = false,
                LogLines = logSnapshot,
                StderrLines = stderrSnapshot,
                UnacknowledgedOutput = streamedOnTimeout ? null : outputSnapshot,
                ExitCode = ScriptExitCodes.Timeout,
                OutputStreamed = streamedOnTimeout
            };
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            throw;
        }

        var exitCode = process.ExitCode;

        if (RunnerPermissionHint.Applies(ranAsRunner, exitCode, logLines))
        {
            logLines.Add(RunnerPermissionHint.Message);
            outputLines.Add(new ScriptOutputLine(RunnerPermissionHint.Message, IsStdErr: false));
            live.Add(RunnerPermissionHint.Message, isStdErr: false);
        }

        Log.Information("[Deploy] Local process exited with code {ExitCode}", exitCode);

        var streamed = await live.EndAsync().ConfigureAwait(false);

        return new ScriptExecutionResult
        {
            Success = exitCode == 0,
            LogLines = logLines,
            StderrLines = stderrLines,
            UnacknowledgedOutput = streamed ? null : outputLines,
            ExitCode = exitCode,
            OutputStreamed = streamed
        };
    }

    // The child gets an allow-listed copy of the server's environment, not all of it: the server's database, Redis, key and certificate settings live there.
    private void ApplyEnvironment(ProcessStartInfo psi, Dictionary<string, string> environmentVariables)
    {
        var environment = _environmentPolicy.Build(ScriptEnvironmentPolicy.CurrentProcessEnvironment(), environmentVariables);

        psi.Environment.Clear();

        foreach (var (key, value) in environment)
            psi.Environment[key] = value;
    }

    // As the unprivileged account, when there is one that works: the script then cannot read the server's /proc/<pid>/environ or its secret files.
    private bool ApplyRunnerUser(ProcessStartInfo psi, string workDir, Dictionary<string, string> environmentVariables)
    {
        var identity = _runnerIdentity();

        if (identity == null) return false;

        ScriptRunnerUser.Chown(workDir, identity);

        psi.UserName = identity.UserName;

        foreach (var name in new[] { "HOME", "USER", "LOGNAME" })
        {
            if (environmentVariables?.ContainsKey(name) == true) continue;

            psi.Environment[name] = name == "HOME" ? identity.Home : identity.UserName;
        }

        return true;
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (process.HasExited) return;

            process.Kill(entireProcessTree: false);

            if (!process.WaitForExit(5000))
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { /* already exited */ }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Deploy] Failed to kill local process");
        }
    }
}
