using System.Text;
using Renci.SshNet;
using Serilog;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Packages.Staging;
using Squid.Core.Services.DeploymentExecution.Runtime;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.Files;
using Squid.Core.Services.DeploymentExecution.Ssh.Packages;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.Core.Services.DeploymentExecution.Ssh;

public class SshExecutionStrategy : IExecutionStrategy
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    private readonly ISshConnectionFactory _connectionFactory;
    private readonly ISshExecutionMutex _executionMutex;
    private readonly IPackageStagingPlanner _stagingPlanner;
    private readonly IRuntimeBundleProvider _runtimeBundleProvider;

    public SshExecutionStrategy(ISshConnectionFactory connectionFactory, ISshExecutionMutex executionMutex, IPackageStagingPlanner stagingPlanner, IRuntimeBundleProvider runtimeBundleProvider)
    {
        _connectionFactory = connectionFactory;
        _executionMutex = executionMutex;
        _stagingPlanner = stagingPlanner;
        _runtimeBundleProvider = runtimeBundleProvider;
    }

    public async Task<ScriptExecutionResult> ExecuteScriptAsync(ScriptExecutionRequest request, CancellationToken ct)
    {
        SshConnectionInfo connectionInfo = null;

        try
        {
            connectionInfo = BuildConnectionInfo(request);

            using var executionLock = await _executionMutex.AcquireAsync(connectionInfo.Host, connectionInfo.Port, SshExecutionMutex.DefaultTimeout, ct).ConfigureAwait(false);
            using var scope = _connectionFactory.CreateScope(connectionInfo);

            var result = await ExecuteWithScopeAsync(scope, request, ct).ConfigureAwait(false);

            return WithHostKeyNotice(result, scope);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            Log.Warning("[SSH] Execution timed out on {Host}", connectionInfo?.Host ?? "unknown");

            return new ScriptExecutionResult
            {
                Success = false,
                ExitCode = ScriptExitCodes.Timeout,
                LogLines = new List<string> { $"SSH script execution timed out" },
                StderrLines = new List<string> { "Timeout" }
            };
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[SSH] Execution failed on {Host}", connectionInfo?.Host ?? "unknown");

            return new ScriptExecutionResult
            {
                Success = false,
                ExitCode = -1,
                LogLines = new List<string> { $"SSH execution error: {ex.Message}" },
                StderrLines = new List<string> { ex.Message }
            };
        }
    }

    // A target with no operator-set fingerprint learns its host key; a first sighting or a later change is said in the deployment log, not only the server log.
    internal static ScriptExecutionResult WithHostKeyNotice(ScriptExecutionResult result, ISshConnectionScope scope)
    {
        if (string.IsNullOrEmpty(scope.HostKeyNotice)) return result;

        var notice = $"[SSH] {scope.HostKeyNotice}";
        result.LogLines ??= new List<string>();
        result.LogLines.Insert(0, notice);

        if (result.UnacknowledgedOutput != null)
        {
            var updated = new List<ScriptOutputLine>(result.UnacknowledgedOutput.Count + 1)
            {
                new(notice, IsStdErr: false)
            };
            updated.AddRange(result.UnacknowledgedOutput);
            result.UnacknowledgedOutput = updated;
        }

        return result;
    }

    /// <summary>
    /// P0-Phase9.2 — cleanup-finally guarantee: workDir cleanup runs on EVERY
    /// exit path (success, exception, cancellation), not just success.
    ///
    /// <para><b>The bug </b>: <c>CleanupRemoteWorkDirectory</c> sat
    /// on the success path. If <c>PrepareRemoteWorkDirectoryAsync</c> threw
    /// after creating the work dir on remote, OR if <c>ExecuteScriptAsync</c>
    /// threw after dropping <c>sensitiveVariables.json</c> to disk, the work
    /// dir was orphaned forever. Result: <c>/tmp</c> filled with stale dirs
    /// AND decrypted password files remained world-readable on the remote.</para>
    ///
    /// <para><b> addition</b>: when cancellation fires (user clicked
    /// "cancel deployment" in the UI), the local polling loop in
    /// <c>SshRemoteShellExecutor.ExecuteAsync</c> exits via OCE — but the
    /// REMOTE bash process keeps running. The finally block now also issues a
    /// best-effort <c>pkill -f &lt;workDir&gt;</c> to terminate any processes
    /// whose argv contains the unique workDir marker. This kills the script
    /// before <c>rm -rf</c> would race with it.</para>
    ///
    /// <para>The cleanup helper is itself wrapped in try/catch (see
    /// <see cref="CleanupRemoteWorkDirectory"/>) — it cannot itself bubble an
    /// exception out of the finally block, so wrapping in finally is safe.</para>
    /// </summary>
    private async Task<ScriptExecutionResult> ExecuteWithScopeAsync(ISshConnectionScope scope, ScriptExecutionRequest request, CancellationToken ct)
    {
        var remoteWorkDir = ResolveVariable(request.Variables, SpecialVariables.Ssh.RemoteWorkingDirectory);
        var resolvedBase = SshPaths.ResolveBaseDirectory(scope.GetSshClient(), remoteWorkDir);
        var workDir = SshPaths.WorkDirectory(request.ServerTaskId, resolvedBase);

        try
        {
            await PrepareRemoteWorkDirectoryAsync(scope, workDir, resolvedBase, request, ct).ConfigureAwait(false);

            return await ExecuteScriptAsync(scope, workDir, resolvedBase, request, ct).ConfigureAwait(false);
        }
        finally
        {
            // : kill straggler processes BEFORE rm -rf so the
            // cleanup doesn't race a still-running script that's writing files
            // back into workDir. Only fires when CT is cancelled — success and
            // non-cancel exception paths skip the kill (process already done).
            if (ct.IsCancellationRequested)
                KillRemoteProcessesForWorkDir(scope, workDir);

            // Best-effort cleanup; CleanupRemoteWorkDirectory swallows its own
            // exceptions to log + continue. Runs on success, exception, AND
            // cancellation — the entire reason this finally block exists.
            CleanupRemoteWorkDirectory(scope, workDir, resolvedBase);
        }
    }

    /// <summary>
    /// best-effort SIGTERM/SIGKILL of remote processes whose argv
    /// contains the per-task workDir marker.
    ///
    /// <para><b>Why this exists</b>: <c>SshRemoteShellExecutor.ExecuteAsync</c>
    /// polls a local async-result loop. When CT cancels, the loop exits via
    /// OCE — but Renci.SshNet's underlying SSH channel does NOT automatically
    /// signal the remote process. The remote bash keeps running until natural
    /// completion (or until the SSH session is torn down on scope.Dispose).
    /// In the worst case (script forks via <c>nohup</c> / <c>setsid</c>), the
    /// process survives session teardown entirely.</para>
    ///
    /// <para>Strategy: send a fresh, short-lived <c>pkill -f workDir</c> over
    /// the same SshClient. workDir is generated per-ServerTaskId
    /// (<c>~/.squid/Work/{ServerTaskId}</c>) so it's unique enough to avoid
    /// false positives across tasks. We send SIGTERM first, then SIGKILL after
    /// 5s grace.</para>
    ///
    /// <para><c>protected internal virtual</c> for the same reason as
    /// <see cref="CleanupRemoteWorkDirectory"/> — test subclass override.</para>
    /// </summary>
    protected internal virtual void KillRemoteProcessesForWorkDir(ISshConnectionScope scope, string workDir)
    {
        try
        {
            var ssh = scope.GetSshClient();

            // Compose into a single shell line: SIGTERM, sleep 5, SIGKILL.
            // <c>true</c> tail makes the overall exit code 0 even if pkill
            // found nothing (which is normal for the success path's defensive
            // call) — we don't want the cleanup helper to log a spurious warn.
            //
            // <b>Boundary anchor</b> [(([^0-9]|$)]: prevents a false-positive
            // kill of CONCURRENT tasks whose ServerTaskId begins with the
            // cancelled task's ID as a prefix. Example: cancelling task 123
            // must NOT kill task 1234. Workspace path is
            // <c>~/.squid/Work/{TaskId}</c> followed by a non-digit (space,
            // slash, quote, or end-of-line) in any real argv. Anchoring
            // against a non-digit character class is POSIX-ERE-portable
            // (GNU pkill / procps-ng / busybox all accept it) — no need for
            // \b which has spotty cross-Unix support.
            SshRemoteShellExecutor.Execute(ssh, BuildKillCommand(workDir), TimeSpan.FromSeconds(15));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[SSH] Best-effort kill of remote processes for {WorkDir} failed", workDir);
        }
    }

    internal static string BuildKillCommand(string workDir)
    {
        var pattern = SshShell.Quote($"{workDir}([^0-9]|$)");

        return $"pkill -TERM -f {pattern} 2>/dev/null; sleep 5; pkill -KILL -f {pattern} 2>/dev/null; true";
    }

    internal static string BuildRemoveWorkDirectoryCommand(string workDir) => $"rm -rf -- {SshShell.Quote(workDir)}";

    private async Task PrepareRemoteWorkDirectoryAsync(ISshConnectionScope scope, string workDir, string baseDir, ScriptExecutionRequest request, CancellationToken ct)
    {
        var sftp = scope.GetSftpClient();

        SshFileTransfer.EnsureDirectoryExists(sftp, workDir);

        UploadScriptFiles(sftp, workDir, request.DeploymentFiles);

        await StageAndExtractPackagesAsync(scope, baseDir, request, ct).ConfigureAwait(false);
    }

    private static void UploadScriptFiles(SftpClient sftp, string workDir, DeploymentFileCollection files)
    {
        if (files == null || files.Count == 0) return;

        foreach (var file in files)
        {
            ValidateRelativePath(file.RelativePath);
            var remotePath = SshPaths.ScriptPath(workDir, file.RelativePath);

            if (file.IsPrivate)
                SshFileTransfer.UploadPrivateBytes(sftp, file.Content, remotePath);
            else
                SshFileTransfer.UploadBytes(sftp, file.Content, remotePath);
        }
    }

    private async Task StageAndExtractPackagesAsync(ISshConnectionScope scope, string baseDir, ScriptExecutionRequest request, CancellationToken ct)
    {
        var packages = request.PackageReferences;
        if (packages == null || packages.Count == 0) return;

        var stagingContext = new SshPackageStagingContext(scope, baseDir);
        var sftp = scope.GetSftpClient();
        var ssh = scope.GetSshClient();
        var isDeployPackage = string.Equals(request.ActionType, SpecialVariables.ActionTypes.TentaclePackage, StringComparison.OrdinalIgnoreCase);

        foreach (var pkg in packages)
        {
            var requirement = new PackageRequirement(pkg.PackageId, pkg.Version, pkg.LocalPath, pkg.SizeBytes, pkg.Hash);

            var plan = await _stagingPlanner.PlanAsync(requirement, stagingContext, ct).ConfigureAwait(false);

            // Deploy a Package keeps the archive in cache only; durable install happens in the deployment script.
            if (isDeployPackage)
                continue;

            var extractDir = SshPaths.PackageExtractDir(baseDir, pkg.PackageId, pkg.Version);
            SshPackageTransfer.ExtractPackage(sftp, ssh, plan.RemotePath, extractDir);
        }
    }

    /// <summary>
    /// Validates a relative upload path. Forward-slash nesting (e.g. <c>content/values.yaml</c>)
    /// is accepted; rooted paths, backslashes, and <c>..</c> traversal segments are rejected.
    /// Mirrors <see cref="DeploymentFile.EnsureValid"/> but is retained here as a defensive
    /// check at the transport seam until handlers emit typed <see cref="DeploymentFile"/>
    /// entries end-to-end.
    /// </summary>
    internal static void ValidateRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new ArgumentException("Relative path cannot be empty");

        if (relativePath.StartsWith('/') || relativePath.StartsWith('\\'))
            throw new ArgumentException($"Relative path must not be rooted: {relativePath}");

        if (relativePath.Length >= 2 && relativePath[1] == ':')
            throw new ArgumentException($"Relative path must not contain a drive letter: {relativePath}");

        if (relativePath.Contains('\\'))
            throw new ArgumentException($"Relative path must use forward slashes: {relativePath}");

        foreach (var segment in relativePath.Split('/'))
        {
            if (segment == "..")
                throw new ArgumentException($"Relative path must not contain '..' segments: {relativePath}");
        }
    }

    private async Task<ScriptExecutionResult> ExecuteScriptAsync(ISshConnectionScope scope, string workDir, string baseDir, ScriptExecutionRequest request, CancellationToken ct)
    {
        var sftp = scope.GetSftpClient();
        var ssh = scope.GetSshClient();

        var scriptName = ResolveScriptFileName(request);
        var scriptPath = SshPaths.ScriptPath(workDir, scriptName);
        var scriptContent = BootstrapIfBash(request, workDir, baseDir);
        var scriptBytes = Encoding.UTF8.GetBytes(scriptContent);

        SshFileTransfer.UploadBytesVerified(sftp, ssh, scriptBytes, scriptPath);
        SshFileTransfer.SetPermissions(sftp, scriptPath, SshFileTransfer.ExecutablePrivateFile);

        var command = BuildExecutionCommand(scriptName, workDir, request);
        var scriptTimeout = request.Timeout ?? DefaultTimeout;

        using var timeoutCts = new CancellationTokenSource(scriptTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        var result = await SshRemoteShellExecutor.ExecuteAsync(ssh, command, scriptTimeout, linkedCts.Token).ConfigureAwait(false);

        var stdoutLines = SplitLines(result.Output);
        var stderrLines = SplitLines(result.Error);

        var outputLines = new List<ScriptOutputLine>(stdoutLines.Count + stderrLines.Count);
        foreach (var line in stdoutLines)
            outputLines.Add(new ScriptOutputLine(line, IsStdErr: false));
        foreach (var line in stderrLines)
            outputLines.Add(new ScriptOutputLine(line, IsStdErr: true));

        return new ScriptExecutionResult
        {
            Success = result.ExitCode == 0,
            ExitCode = result.ExitCode,
            LogLines = stdoutLines,
            StderrLines = stderrLines,
            UnacknowledgedOutput = outputLines
        };
    }

    /// <summary>
    /// <c>protected internal virtual</c> so unit tests can observe / count calls
    /// via a test subclass override. Production behaviour: best-effort
    /// <c>rm -rf</c> of the workDir + retention sweep over older sibling dirs.
    /// Swallows all exceptions to keep finally-block invocations safe.
    /// </summary>
    protected internal virtual void CleanupRemoteWorkDirectory(ISshConnectionScope scope, string workDir, string baseDir)
    {
        try
        {
            var ssh = scope.GetSshClient();
            SshRemoteShellExecutor.Execute(ssh, BuildRemoveWorkDirectoryCommand(workDir), TimeSpan.FromSeconds(15));

            CleanupOldWorkDirectories(scope, baseDir);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[SSH] Failed to clean up remote work directory {WorkDir}", workDir);
        }
    }

    internal const int RetentionKeepCount = 10;
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(30);

    private static void CleanupOldWorkDirectories(ISshConnectionScope scope, string baseDir)
    {
        try
        {
            var ssh = scope.GetSshClient();
            var workParent = $"{baseDir}/Work";

            // List directories sorted oldest-first, skip the most recent N, delete the rest
            var cleanupCommand = BuildOldWorkDirectoriesCleanupCommand(workParent);
            SshRemoteShellExecutor.Execute(ssh, cleanupCommand, CleanupTimeout);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[SSH] Best-effort cleanup of old work directories failed");
        }
    }

    // Names are read line by line and handed to rm as one argument each: no xargs, which would re-read quotes and backslashes in a name.
    internal static string BuildOldWorkDirectoriesCleanupCommand(string workParent)
    {
        return $"cd -- {SshShell.Quote(workParent)} 2>/dev/null && ls -1dt */ 2>/dev/null | tail -n +{RetentionKeepCount + 1} | while IFS= read -r old; do rm -rf -- \"$old\"; done";
    }

    private static SshConnectionInfo BuildConnectionInfo(ScriptExecutionRequest request)
    {
        var host = ResolveVariable(request.Variables, SpecialVariables.Ssh.Host);
        var port = int.TryParse(ResolveVariable(request.Variables, SpecialVariables.Ssh.Port), out var p) ? p : 22;
        var fingerprint = ResolveVariable(request.Variables, SpecialVariables.Ssh.Fingerprint);

        var username = ResolveVariable(request.Variables, SpecialVariables.Account.Username);
        var privateKey = ResolveVariable(request.Variables, SpecialVariables.Account.SshPrivateKeyFile);
        var passphrase = ResolveVariable(request.Variables, SpecialVariables.Account.SshPassphrase);
        var password = ResolveVariable(request.Variables, SpecialVariables.Account.Password);

        var proxyTypeStr = ResolveVariable(request.Variables, SpecialVariables.Ssh.ProxyType);
        Enum.TryParse<Message.Enums.SshProxyType>(proxyTypeStr, ignoreCase: true, out var proxyType);
        var proxyHost = ResolveVariable(request.Variables, SpecialVariables.Ssh.ProxyHost);
        var proxyPort = int.TryParse(ResolveVariable(request.Variables, SpecialVariables.Ssh.ProxyPort), out var pp) ? pp : 0;
        var proxyUsername = ResolveVariable(request.Variables, SpecialVariables.Ssh.ProxyUsername);
        var proxyPassword = ResolveVariable(request.Variables, SpecialVariables.Ssh.ProxyPassword);

        return new SshConnectionInfo(host, port, username, privateKey, passphrase, password, fingerprint, TimeSpan.FromSeconds(30), proxyType, proxyHost, proxyPort, proxyUsername, proxyPassword, request.Machine?.Id ?? 0);
    }

    private static string ResolveVariable(List<VariableDto> variables, string name)
    {
        return variables?
            .FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase))
            ?.Value ?? string.Empty;
    }

    internal string BootstrapIfBash(ScriptExecutionRequest request, string workDir, string baseDir)
    {
        if (request.Syntax is Message.Models.Deployments.Execution.ScriptSyntax.PowerShell or Message.Models.Deployments.Execution.ScriptSyntax.Python)
            return request.ScriptBody ?? string.Empty;

        var bundle = _runtimeBundleProvider.GetBundle(RuntimeBundleKind.Bash);

        return bundle.Wrap(new RuntimeBundleWrapContext
        {
            UserScriptBody = request.ScriptBody,
            WorkDirectory = workDir,
            BaseDirectory = baseDir,
            ServerTaskId = request.ServerTaskId,
            Variables = request.Variables ?? (IReadOnlyList<VariableDto>)Array.Empty<VariableDto>()
        });
    }

    private static string ResolveScriptFileName(ScriptExecutionRequest request)
    {
        return request.Syntax switch
        {
            Message.Models.Deployments.Execution.ScriptSyntax.PowerShell => "script.ps1",
            Message.Models.Deployments.Execution.ScriptSyntax.Python => "script.py",
            _ => "script.sh"
        };
    }

    internal static string BuildExecutionCommandLine(string workDir, string runner) => $"cd -- {SshShell.Quote(workDir)} && {runner}";

    private static string BuildExecutionCommand(string scriptName, string workDir, ScriptExecutionRequest request)
    {
        var runner = request.Syntax switch
        {
            Message.Models.Deployments.Execution.ScriptSyntax.PowerShell => $"pwsh -NoProfile -NonInteractive -File {SshShell.Quote("./" + scriptName)}",
            Message.Models.Deployments.Execution.ScriptSyntax.Python => $"python3 {SshShell.Quote("./" + scriptName)}",
            _ => $"bash {SshShell.Quote("./" + scriptName)}"
        };

        return BuildExecutionCommandLine(workDir, runner);
    }

    private static List<string> SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return new List<string>();

        return text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
    }
}
