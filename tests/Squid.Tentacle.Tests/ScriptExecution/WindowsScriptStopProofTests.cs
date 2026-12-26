using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Message.Models.Deployments.Execution;
using Squid.Tentacle.Platform;
using Squid.Tentacle.ScriptExecution;
using Squid.Tentacle.ScriptExecution.State;
using Squid.Tentacle.ScriptExecution.V2;
using Squid.Tentacle.Tests.Support;
using Squid.Tentacle.Tests.Support.Collections;

namespace Squid.Tentacle.Tests.ScriptExecution;

[Collection(TentacleEnvVarMutatorsCollection.Name)]
[Trait("Category", TentacleTestCategories.WindowsTentacleE2E)]
public sealed class WindowsScriptStopProofTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private readonly string _ledgerPath = Directory.CreateTempSubdirectory("squid-win-stop-").FullName;
    private readonly ScriptTicket _ticket = new(Guid.NewGuid().ToString("N"));
    private readonly LocalScriptService _service;

    public WindowsScriptStopProofTests() => _service = NewService();

    [WindowsStopTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FailedWindowsLaunch_FencesRetriesAndConfirmsOnlyTheDispatchEpoch(bool v2, bool failPipeSetup)
    {
        var launchAttempts = 0;
        _service.ConfigureWindowsStartInfoForTests = info =>
        {
            launchAttempts++;
            var inFlight = Cancel(_service, !v2);
            inFlight.StopConfirmed.ShouldBeFalse();
            inFlight.ConfirmsStopFor(_ticket, ScriptTombstoneStore.StopFenceEpoch).ShouldBeFalse();
            if (failPipeSetup)
                info.StandardOutputEncoding = new FailingOutputEncoding();
            else
                info.FileName = Path.Combine(_ledgerPath, "missing-script-executable.exe");
        };

        var error = Should.Throw<WindowsScriptJob.NotStartedException>(() => Start(_service, v2, "exit 42"));
        if (failPipeSetup)
            error.InnerException.ShouldBeOfType<IOException>().Message.ShouldBe(FailingOutputEncoding.ErrorMessage);
        else
            error.InnerException.ShouldBeOfType<Win32Exception>().NativeErrorCode.ShouldBe(2);

        var stop = Cancel(_service, v2);
        stop.State.ShouldBe(AgentScriptState.Completed);
        stop.ExitCode.ShouldBe(ScriptExitCodes.Canceled);
        stop.KnownTicketStopConfirmed.ShouldBeFalse();
        stop.ConfirmsStopFor(_ticket).ShouldBeFalse();
        stop.ConfirmsStopFor(_ticket, Guid.NewGuid().ToString("N")).ShouldBeFalse();
        stop.ConfirmsStopFor(_ticket, ScriptTombstoneStore.StopFenceEpoch).ShouldBeTrue();

        Start(_service, !v2, "exit 42");
        launchAttempts.ShouldBe(1);
        _service.IsRunningScript(_ticket.TaskId).ShouldBeFalse();
        new ScriptTombstoneStore(_ledgerPath).HasLaunchIntent(_ticket.TaskId).ShouldBeFalse();
        Directory.Exists(LocalScriptService.ResolveWorkDir(_ticket.TaskId)).ShouldBeFalse();
        Cancel(NewService(), !v2).ConfirmsStopFor(_ticket, ScriptTombstoneStore.StopFenceEpoch).ShouldBeTrue();
    }

    [WindowsStopFact]
    public async Task NaturalChildExit_ReleasesIsolationAndPersistsRootResultWithoutAnRpc()
    {
        var drainTimeout = TimeSpan.FromMilliseconds(100);
        var service = NewService(drainTimeout);
        var nextTicket = new ScriptTicket(Guid.NewGuid().ToString("N"));
        const string mutex = "windows-job-exit";
        var workDir = LocalScriptService.ResolveWorkDir(_ticket.TaskId);
        var ledger = new ScriptTombstoneStore(_ledgerPath);

        try
        {
            Start(service, true, """
                @'
                $deadline = [DateTime]::UtcNow.AddSeconds(30)
                while (-not (Test-Path release-child)) {
                    if ([DateTime]::UtcNow -ge $deadline) { exit 1 }
                    Start-Sleep -Milliseconds 50
                }
                exit 0
                '@ | Set-Content -Path child.ps1
                $child = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File child.ps1' -NoNewWindow -PassThru
                Set-Content -Path child.pid -Value $child.Id
                Set-Content -Path root.pid -Value $PID
                exit 42
                """, isolationMutex: mutex);

            using var child = Process.GetProcessById(await WaitForPid("child.pid"));
            var rootPid = await WaitForPid("root.pid");
            await WaitUntil(() => HasExited(rootPid));

            // A competing script keeps timing out until the child has exited, even past the root's drain deadline.
            var blocked = Should.Throw<InvalidOperationException>(() =>
                Start(service, false, "exit 0", nextTicket, mutex, TimeSpan.FromSeconds(1)));
            blocked.Message.ShouldContain("isolation mutex");
            child.HasExited.ShouldBeFalse();
            ledger.HasLocalProcessGroupExit(_ticket.TaskId).ShouldBeFalse();

            File.WriteAllText(Path.Combine(workDir, "release-child"), "");
            using var cts = new CancellationTokenSource(Timeout);
            await child.WaitForExitAsync(cts.Token);
            child.ExitCode.ShouldBe(0);

            // No GetStatus, Complete or Cancel on the first ticket has driven its exit handling.
            Start(service, false, "exit 0", nextTicket, mutex, TimeSpan.FromSeconds(5));
            ledger.HasLocalProcessGroupExit(_ticket.TaskId).ShouldBeTrue();
            var state = new ScriptStateStore(workDir).Load();
            state.Progress.ShouldBe(ScriptProgress.Complete);
            state.ExitCode.ShouldBe(42);
        }
        finally
        {
            Cancel(service, true);
            service.CancelScript(new CancelScriptCommand(nextTicket, 0));
        }
    }

    [WindowsStopTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_AfterRootExit_StopsLiveChildAndGrandchild_AndPersistsProof(bool v2)
    {
        Start(_service, v2, """
            @'
            $child = Start-Process -FilePath "$env:SystemRoot\System32\ping.exe" -ArgumentList '-n 120 127.0.0.1' -NoNewWindow -PassThru
            Set-Content -Path grandchild.pid -Value $child.Id
            Wait-Process -Id $child.Id
            '@ | Set-Content -Path child.ps1
            $nested = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File child.ps1' -NoNewWindow -PassThru
            Set-Content -Path child.pid -Value $nested.Id
            Set-Content -Path root.pid -Value $PID
            exit 0
            """);

        using var child = Process.GetProcessById(await WaitForPid("child.pid"));
        using var grandchild = Process.GetProcessById(await WaitForPid("grandchild.pid"));
        var rootPid = await WaitForPid("root.pid");
        await WaitUntil(() => HasExited(rootPid));
        child.HasExited.ShouldBeFalse();
        grandchild.HasExited.ShouldBeFalse();

        if (v2)
            _service.GetStatus(new ScriptStatusRequestV2(_ticket, 0)).State.ShouldBe(ScriptStateV2.Running);
        else
            _service.GetStatus(new ScriptStatusRequest(_ticket, 0)).State.ShouldBe(ProcessState.Running);

        // A fresh instance without the job handle cannot infer stop from the root PID.
        Cancel(NewService(), v2).KnownTicketStopConfirmed.ShouldBeFalse();

        var stop = Cancel(_service, v2);
        stop.ConfirmsStopFor(_ticket).ShouldBeTrue();
        stop.ExitCode.ShouldBe(ScriptExitCodes.Canceled);
        child.HasExited.ShouldBeTrue();
        grandchild.HasExited.ShouldBeTrue();
        stop.ConfirmsStopFor(new ScriptTicket(Guid.NewGuid().ToString("N"))).ShouldBeFalse();

        // A lost acknowledgement can be retried with either protocol after agent restart.
        Cancel(NewService(), !v2).ConfirmsStopFor(_ticket).ShouldBeTrue();
    }

    [WindowsStopTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Complete_PreservesWorkingDirectoryOutputAndExitCode_ThenCancelUsesReceipt(bool v2)
    {
        Start(_service, v2, """
            Set-Content -Path working-dir.txt -Value 'in workspace'
            Write-Output 'stdout marker'
            [Console]::Error.WriteLine('stderr marker')
            exit 42
            """);
        var logs = new List<ProcessOutput>();

        await WaitUntil(() =>
        {
            if (v2)
            {
                var status = _service.GetStatus(new ScriptStatusRequestV2(_ticket, 0));
                if (status.State != ScriptStateV2.Completed) return false;
                status.ExitCode.ShouldBe(42);
                logs.AddRange(status.Logs);
            }
            else
            {
                var status = _service.GetStatus(new ScriptStatusRequest(_ticket, 0));
                if (status.State != ProcessState.Complete) return false;
                status.ExitCode.ShouldBe(42);
                logs.AddRange(status.Logs);
            }
            return true;
        });

        File.ReadAllText(Path.Combine(LocalScriptService.ResolveWorkDir(_ticket.TaskId), "working-dir.txt")).Trim().ShouldBe("in workspace");
        logs.ShouldContain(line => line.Text == "stdout marker" && line.Source == ProcessOutputSource.StdOut);
        logs.ShouldContain(line => line.Text == "stderr marker" && line.Source == ProcessOutputSource.StdErr);

        if (v2)
            _service.CompleteScript(new CompleteScriptCommandV2(_ticket, 0)).Outcome.ShouldBe(CompleteScriptOutcomeV2.Completed);
        else
            _service.CompleteScript(new CompleteScriptCommand(_ticket, 0)).ExitCode.ShouldBe(42);

        Cancel(NewService(), !v2).ConfirmsStopFor(_ticket).ShouldBeTrue();
    }

    [WindowsStopFact]
    public async Task ClosingJobHandle_StopsAnActiveRootAndChild()
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            WorkingDirectory = _ledgerPath,
            CreateNoWindow = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", """
            $child = Start-Process -FilePath "$env:SystemRoot\System32\ping.exe" -ArgumentList '-n 120 127.0.0.1' -NoNewWindow -PassThru
            Set-Content -Path child.pid -Value $child.Id
            Wait-Process -Id $child.Id
            """ })
            info.ArgumentList.Add(argument);

        var (process, job) = WindowsScriptJob.Start(info);
        using (process)
        using (job)
        {
            var pid = await WaitForPid("child.pid", _ledgerPath);
            using var child = Process.GetProcessById(pid);
            child.HasExited.ShouldBeFalse();
            job.Dispose(); // Simulates the kernel closing the agent's last job handle.
            using var cts = new CancellationTokenSource(Timeout);
            await Task.WhenAll(child.WaitForExitAsync(cts.Token), process.WaitForExitAsync(cts.Token));
        }
    }

    [WindowsStopTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrashedWindowsTentacle_CancelRecoversFromDeadJobOwnerEpoch(bool v2)
    {
        var ledger = new ScriptTombstoneStore(_ledgerPath);
        ledger.RecordLaunchIntent(_ticket.TaskId);
        ledger.RecordWindowsJobOwner(_ticket.TaskId, Guid.NewGuid().ToString("N"), int.MaxValue, DateTimeOffset.UtcNow - TimeSpan.FromHours(1));

        var restarted = NewService();
        restarted.ProcessEpochOverrideForTests = Guid.NewGuid().ToString("N");

        var stop = Cancel(restarted, v2);
        stop.ConfirmsStopFor(_ticket).ShouldBeTrue();
        stop.KnownTicketStopConfirmed.ShouldBeTrue();
        ledger.HasLaunchIntent(_ticket.TaskId).ShouldBeFalse();
        ledger.ReadWindowsJobOwner(_ticket.TaskId).ShouldBeNull();
    }

    [WindowsStopFact]
    public async Task NormalDeployment_WithoutRequireProcessTreeStop_CompletesWithoutKillingDetachedChild()
    {
        var service = NewService(TimeSpan.FromMilliseconds(500));
        var ledger = new ScriptTombstoneStore(_ledgerPath);

        Start(service, true, """
            $child = Start-Process -FilePath "$env:SystemRoot\System32\ping.exe" -ArgumentList '-n 30 127.0.0.1' -NoNewWindow -PassThru
            Set-Content -Path child.pid -Value $child.Id
            Write-Output 'normal-deploy-output'
            exit 0
            """, requireProcessTreeStop: false);

        using var child = Process.GetProcessById(await WaitForPid("child.pid"));
        try
        {
            await WaitUntil(() => service.GetStatus(new ScriptStatusRequestV2(_ticket, 0)).State == ScriptStateV2.Completed);
            var complete = service.CompleteScript(new CompleteScriptCommandV2(_ticket, 0));
            complete.Outcome.ShouldBe(CompleteScriptOutcomeV2.Completed);
            complete.FinalStatus!.ExitCode.ShouldBe(0);
            child.HasExited.ShouldBeFalse("normal deployment must not kill detached background children on job close");
            ledger.ReadWindowsJobOwner(_ticket.TaskId).ShouldBeNull();
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
    }

    private LocalScriptService NewService(TimeSpan? drainTimeout = null)
        => new(new ScriptStateStoreFactory(), null, new ScriptTombstoneStore(_ledgerPath))
        {
            OutputDrainTimeout = drainTimeout ?? LocalScriptService.DefaultOutputDrainTimeout
        };

    private void Start(LocalScriptService service, bool v2, string script, ScriptTicket ticket = null,
        string isolationMutex = null, TimeSpan? mutexTimeout = null, bool requireProcessTreeStop = true)
    {
        ticket ??= _ticket;
        var isolation = isolationMutex == null ? ScriptIsolationLevel.NoIsolation : ScriptIsolationLevel.FullIsolation;
        if (v2)
            service.StartScript(new StartScriptCommandV2
            {
                ScriptTicket = ticket,
                ScriptBody = script,
                TaskId = "123",
                ScriptSyntax = ScriptType.PowerShell,
                Isolation = isolation,
                IsolationMutexName = isolationMutex,
                ScriptIsolationMutexTimeout = mutexTimeout ?? Timeout,
                RequireProcessTreeStop = requireProcessTreeStop
            });
        else
            service.StartScript(new StartScriptCommand(ticket, script, isolation,
                mutexTimeout ?? Timeout, isolationMutex, [], "123", TimeSpan.Zero)
            {
                ScriptSyntax = ScriptType.PowerShell,
                RequireProcessTreeStop = requireProcessTreeStop
            });
    }

    private AgentScriptStatus Cancel(LocalScriptService service, bool v2)
    {
        var response = v2
            ? service.CancelScript(new CancelScriptCommandV2(_ticket, 0))
            : ScriptV2Mapping.FromV1Terminal(service.CancelScript(new CancelScriptCommand(_ticket, 0)));

        return new AgentScriptStatus(response.Ticket,
            response.State == ScriptStateV2.Completed ? AgentScriptState.Completed : AgentScriptState.Pending,
            response.ExitCode, response.Logs, response.NextLogSequence)
        {
            StopConfirmed = response.StopConfirmed,
            KnownTicketStopConfirmed = response.KnownTicketStopConfirmed,
            StartFenceEpoch = response.StartFenceEpoch
        };
    }

    private async Task<int> WaitForPid(string file, string directory = null)
    {
        const int SharingViolation = unchecked((int)0x80070020);
        var path = Path.Combine(directory ?? LocalScriptService.ResolveWorkDir(_ticket.TaskId), file);
        var pid = 0;
        await WaitUntil(() =>
        {
            if (!File.Exists(path)) return false;

            try
            {
                return int.TryParse(File.ReadAllText(path).Trim(), out pid);
            }
            catch (IOException ex) when (ex.HResult == SharingViolation)
            {
                // Set-Content can create the file before it closes the write handle.
                return false;
            }
        });
        return pid;
    }

    private static bool HasExited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException) { return true; }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(Timeout);
        while (!condition()) await Task.Delay(50, cts.Token);
    }

    public void Dispose()
    {
        _service.CancelScript(new CancelScriptCommand(_ticket, 0));
        Directory.Delete(_ledgerPath, recursive: true);
    }

    private sealed class FailingOutputEncoding : UTF8Encoding
    {
        public const string ErrorMessage = "Injected Windows pipe reader setup failure";

        public override Decoder GetDecoder() => throw new IOException(ErrorMessage);
    }
}

public sealed class WindowsStopTheoryAttribute : TheoryAttribute
{
    public WindowsStopTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Requires a real Windows process job.";
    }
}

public sealed class WindowsStopFactAttribute : FactAttribute
{
    public WindowsStopFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Requires a real Windows process job.";
    }
}
