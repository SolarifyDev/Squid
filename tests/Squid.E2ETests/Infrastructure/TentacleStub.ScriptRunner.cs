using System.Collections.Concurrent;
using System.Diagnostics;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.E2ETests.Helpers;
using Squid.Tentacle.Platform;
using Squid.Tentacle.ScriptExecution.V2;

namespace Squid.E2ETests.Infrastructure;

public partial class TentacleStub
{
    private sealed class ScriptRunner : IScriptService
    {
        private readonly string _kubeconfigPath;
        private readonly ConcurrentDictionary<string, RunningScript> _scripts = new();
        private readonly ConcurrentDictionary<string, byte> _stopped = new();
        private readonly TicketLockStripes _ticketLocks = new();

        public ScriptRunner(string kubeconfigPath)
        {
            _kubeconfigPath = kubeconfigPath;
        }

        public ScriptStatusResponse StartScript(StartScriptCommand command)
        {
            if (command.ScriptTicket == null)
                throw new ArgumentException("StartScriptCommand.ScriptTicket is required", nameof(command));

            lock (_ticketLocks.For(command.ScriptTicket.TaskId)) return StartTrackedScript(command);
        }

        private ScriptStatusResponse StartTrackedScript(StartScriptCommand command)
        {
            var ticketId = command.ScriptTicket.TaskId;

            if (_stopped.ContainsKey(ticketId)) return Stopped(command.ScriptTicket, [], 0);

            if (_scripts.ContainsKey(ticketId))
                return new ScriptStatusResponse(command.ScriptTicket, ProcessState.Running, 0, new List<ProcessOutput>(), 0);

            var workDir = Path.Combine(Path.GetTempPath(), $"tentacle-stub-{ticketId}");
            Directory.CreateDirectory(workDir);

            WriteScriptFile(workDir, command.ScriptBody);
            WriteAdditionalFiles(workDir, command.Files);

            var startInfo = BuildBashStartInfo(workDir);
            var (process, group) = command.RequireProcessTreeStop
                ? UnixScriptProcessGroup.Start(startInfo)
                : (Process.Start(startInfo)!, null);
            var running = new RunningScript(process, group, workDir, command.RequireProcessTreeStop);
            AttachOutputHandlers(process, running);

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            _scripts[ticketId] = running;

            return new ScriptStatusResponse(command.ScriptTicket, ProcessState.Running, 0, new List<ProcessOutput>(), 0);
        }

        public ScriptStatusResponse GetStatus(ScriptStatusRequest request)
        {
            lock (_ticketLocks.For(request.Ticket.TaskId)) return GetTrackedStatus(request);
        }

        private ScriptStatusResponse GetTrackedStatus(ScriptStatusRequest request)
        {
            if (!_scripts.TryGetValue(request.Ticket.TaskId, out var running))
            {
                return new ScriptStatusResponse(
                    request.Ticket, ProcessState.Complete, ScriptExitCodes.UnknownResult, new List<ProcessOutput>(), 0);
            }

            var logs = DrainLogs(running, request.LastLogSequence);
            var state = running.Process.HasExited ? ProcessState.Complete : ProcessState.Running;
            var exitCode = running.Process.HasExited ? running.Process.ExitCode : 0;

            return new ScriptStatusResponse(
                request.Ticket, state, exitCode, logs, running.LogSequence);
        }

        public ScriptStatusResponse CompleteScript(CompleteScriptCommand command)
        {
            lock (_ticketLocks.For(command.Ticket.TaskId)) return CompleteTrackedScript(command);
        }

        private ScriptStatusResponse CompleteTrackedScript(CompleteScriptCommand command)
        {
            if (!_scripts.TryRemove(command.Ticket.TaskId, out var running))
            {
                return new ScriptStatusResponse(
                    command.Ticket, ProcessState.Complete, ScriptExitCodes.UnknownResult, new List<ProcessOutput>(), 0);
            }

            if (!running.Process.HasExited)
                running.Process.WaitForExit(TimeSpan.FromSeconds(30));

            // After WaitForExit(TimeSpan) returns, the process is exited but
            // pending OutputDataReceived / ErrorDataReceived events may not have
            // dispatched yet. WaitForExit() with no arguments blocks until BOTH
            // the process has exited AND all output-redirect events have fired,
            // so the next DrainLogs sees every echo. Without this, fast scripts
            // (e.g. `echo 'hello' >&2; exit 0`) report Complete to the polling
            // observer before any stdout/stderr events reach OutputQueue → logs
            // are silently dropped → LogSink.ContainsMessage(...) fails.
            running.Process.WaitForExit();

            var logs = DrainLogs(running, command.LastLogSequence);
            var exitCode = running.Process.HasExited ? running.Process.ExitCode : ScriptExitCodes.Timeout;

            CleanupWorkDir(running.WorkDir);
            running.Process.Dispose();

            return new ScriptStatusResponse(
                command.Ticket, ProcessState.Complete, exitCode, logs, running.LogSequence);
        }

        public ScriptStatusResponse CancelScript(CancelScriptCommand command)
        {
            lock (_ticketLocks.For(command.Ticket.TaskId)) return CancelTrackedScript(command);
        }

        private ScriptStatusResponse CancelTrackedScript(CancelScriptCommand command)
        {
            var ticketId = command.Ticket.TaskId;
            if (_stopped.ContainsKey(ticketId)) return Stopped(command.Ticket, [], command.LastLogSequence);

            var pending = new ScriptStatusResponse(command.Ticket, ProcessState.Pending, 0, [], command.LastLogSequence);
            if (!_scripts.TryGetValue(ticketId, out var running)) return pending;

            if (!running.RequireProcessTreeStop)
            {
                try
                {
                    if (!running.Process.HasExited)
                    {
                        running.Process.Kill(entireProcessTree: true);
                        running.Process.WaitForExit(TimeSpan.FromSeconds(5));
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    Serilog.Log.Warning(ex, "TentacleStub could not stop ordinary script {TicketId}", ticketId);
                }

                _scripts.TryRemove(ticketId, out _);
                CleanupWorkDir(running.WorkDir);
                running.Process.Dispose();
                return new ScriptStatusResponse(command.Ticket, ProcessState.Complete, ScriptExitCodes.Canceled,
                    DrainLogs(running, command.LastLogSequence), running.LogSequence);
            }

            try
            {
                if (running.Group is not { } group)
                {
                    if (!running.Process.HasExited)
                        running.Process.Kill(entireProcessTree: true);
                    return pending;
                }

                if (!group.HasExited()) group.Kill();
                var wait = Stopwatch.StartNew();
                while (!running.Process.HasExited || !group.HasExited())
                {
                    if (wait.Elapsed >= TimeSpan.FromSeconds(5)) return pending;
                    Thread.Sleep(50);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return pending;
            }

            _stopped[ticketId] = 0;
            _scripts.TryRemove(ticketId, out _);
            var logs = DrainLogs(running, command.LastLogSequence);

            CleanupWorkDir(running.WorkDir);
            running.Process.Dispose();

            return Stopped(command.Ticket, logs, running.LogSequence);
        }

        private static ScriptStatusResponse Stopped(ScriptTicket ticket, List<ProcessOutput> logs, long next)
            => new(ticket, ProcessState.Complete, ScriptExitCodes.Canceled, logs, next)
            {
                StopConfirmed = true,
                KnownTicketStopConfirmed = true
            };

        private static void WriteScriptFile(string workDir, string scriptBody)
        {
            var scriptPath = Path.Combine(workDir, "script.sh");
            File.WriteAllText(scriptPath, scriptBody);
        }

        private static void WriteAdditionalFiles(string workDir, List<ScriptFile> files)
        {
            if (files == null) return;

            foreach (var file in files)
            {
                var filePath = Path.Combine(workDir, file.Name);
                var fileDir = Path.GetDirectoryName(filePath);

                if (!string.IsNullOrEmpty(fileDir) && !Directory.Exists(fileDir))
                    Directory.CreateDirectory(fileDir);

                var tempPath = Path.GetTempFileName();

                try
                {
                    file.Contents.Receiver()
                        .SaveToAsync(tempPath, CancellationToken.None)
                        .GetAwaiter().GetResult();

                    File.Move(tempPath, filePath, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    Serilog.Log.Warning(ex, "TentacleStub failed writing additional file {FileName} into {WorkDir}", file.Name, workDir);
                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch (IOException deleteEx)
                    {
                        Serilog.Log.Warning(deleteEx, "TentacleStub failed cleaning up temp file {TempPath}", tempPath);
                    }
                }
            }
        }

        private ProcessStartInfo BuildBashStartInfo(string workDir)
        {
            var homeBin = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "bin");

            // Prefer an absolute calamari directory resolution so Deploy Package scripts
            // can find squid-calamari even when concurrent tests mutate process PATH.
            var anchorDir = Path.GetDirectoryName(typeof(TentacleStub).Assembly.Location)!;
            var calamariDir = CalamariPathHelper.FindCalamariDirectory(anchorDir);
            var inheritedPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            var pathParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(calamariDir))
                pathParts.Add(calamariDir);
            pathParts.Add(homeBin);
            pathParts.Add("/usr/local/bin");
            pathParts.Add("/opt/homebrew/bin");
            pathParts.Add("/usr/bin");
            pathParts.Add("/bin");
            pathParts.Add("/usr/sbin");
            pathParts.Add("/sbin");
            if (!string.IsNullOrEmpty(inheritedPath))
                pathParts.Add(inheritedPath);
            var pathValue = string.Join(":", pathParts);

            var startInfo = new ProcessStartInfo
            {
                FileName = "bash",
                WorkingDirectory = workDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("script.sh");

            // Only set KUBECONFIG when a kubeconfig was supplied — Listening / Polling
            // E2E for non-K8s scripts (echo, exit) doesn't have one. Setting null here
            // throws ArgumentNullException, which prevents the script from running and
            // leaves the LogSink empty — surfacing as "ContainsMessage was false".
            if (!string.IsNullOrEmpty(_kubeconfigPath))
                startInfo.Environment["KUBECONFIG"] = _kubeconfigPath;
            startInfo.Environment["PATH"] = pathValue;
            startInfo.Environment["HOME"] =
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            return startInfo;
        }

        private static void AttachOutputHandlers(Process process, RunningScript running)
        {
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null)
                    running.OutputQueue.Enqueue(
                        new ProcessOutput(ProcessOutputSource.StdOut, e.Data));
            };

            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null)
                    running.OutputQueue.Enqueue(
                        new ProcessOutput(ProcessOutputSource.StdErr, e.Data));
            };
        }

        private static List<ProcessOutput> DrainLogs(RunningScript running, long lastLogSequence)
        {
            var logs = new List<ProcessOutput>();

            while (running.OutputQueue.TryDequeue(out var output))
            {
                logs.Add(output);
                running.LogSequence++;
            }

            return logs;
        }

        private static void CleanupWorkDir(string workDir)
        {
            try
            {
                if (Directory.Exists(workDir))
                    Directory.Delete(workDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Serilog.Log.Warning(ex, "TentacleStub failed cleaning up work directory {WorkDir}", workDir);
            }
        }

        private sealed class RunningScript
        {
            public Process Process { get; }
            public UnixScriptProcessGroup Group { get; }
            public bool RequireProcessTreeStop { get; }
            public string WorkDir { get; }
            public ConcurrentQueue<ProcessOutput> OutputQueue { get; } = new();
            public long LogSequence { get; set; }

            public RunningScript(Process process, UnixScriptProcessGroup group, string workDir, bool requireProcessTreeStop)
            {
                Process = process;
                Group = group;
                RequireProcessTreeStop = requireProcessTreeStop;
                WorkDir = workDir;
            }
        }
    }
}
