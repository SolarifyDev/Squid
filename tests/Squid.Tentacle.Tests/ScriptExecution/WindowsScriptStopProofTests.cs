using System.Diagnostics;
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_AfterRootExit_StopsLiveChildAndGrandchild_AndPersistsProof(bool v2)
    {
        Start(v2, """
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
        Start(v2, """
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

    private LocalScriptService NewService()
        => new(new ScriptStateStoreFactory(), null, new ScriptTombstoneStore(_ledgerPath));

    private void Start(bool v2, string script)
    {
        if (v2)
            _service.StartScript(new StartScriptCommandV2
            {
                ScriptTicket = _ticket,
                ScriptBody = script,
                TaskId = "123",
                ScriptSyntax = ScriptType.PowerShell
            });
        else
            _service.StartScript(new StartScriptCommand(_ticket, script, ScriptIsolationLevel.NoIsolation,
                Timeout, null, [], "123", TimeSpan.Zero) { ScriptSyntax = ScriptType.PowerShell });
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
        var path = Path.Combine(directory ?? LocalScriptService.ResolveWorkDir(_ticket.TaskId), file);
        var pid = 0;
        await WaitUntil(() => File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), out pid));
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
