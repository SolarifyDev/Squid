using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Tentacle.Platform;
using Squid.Tentacle.ScriptExecution;
using Squid.Tentacle.ScriptExecution.Logging;
using Squid.Tentacle.ScriptExecution.State;
using Squid.Tentacle.ScriptExecution.V2;

namespace Squid.Tentacle.Tests.ScriptExecution;

/// <summary>
/// Fidelity tier: HIGH — real <see cref="LocalScriptService"/> and real bash. The scripts leave a background child that
/// inherits stdout (<c>sleep 8 &amp;</c> without redirect), the shape of <c>nohup app &amp;</c>: the shell exits at once but the pipe
/// stays open for the child's lifetime. Parameterless <c>Process.WaitForExit()</c> blocks for that whole lifetime.
/// </summary>
[Trait("Category", "LinuxTentacleScriptExitPersistenceE2E")]
public class LocalScriptServiceBoundedDrainTests : IDisposable
{
    private const string LeakyScript = "echo own-output; sleep 0.4; sleep 8 & exit 3";
    private static readonly TimeSpan Bound = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan MustReturnWithin = TimeSpan.FromSeconds(5);

    private readonly string _tombstoneDir = Path.Combine(Path.GetTempPath(), $"squid-drain-tombstones-{Guid.NewGuid():N}");
    private readonly List<string> _tickets = new();
    private readonly List<LocalScriptService> _services = new();

    public LocalScriptServiceBoundedDrainTests()
    {
        DiskSpaceChecker.Enabled = false;
    }

    [Fact]
    public void RestartWithLaunchIntentButNoTreeReceipt_DoesNotConfirmStopInEitherProtocol()
    {
        var ticket = NewTicket();
        var ledger = new ScriptTombstoneStore(_tombstoneDir);
        ledger.RecordLaunchIntent(ticket.TaskId);
        var restarted = NewService();

        var v1 = restarted.CancelScript(new CancelScriptCommand(ticket, 0));
        v1.State.ShouldBe(ProcessState.Pending);
        v1.StopConfirmed.ShouldBeFalse();
        v1.KnownTicketStopConfirmed.ShouldBeFalse();
        v1.StartFenceEpoch.ShouldBeNullOrEmpty();

        var v2 = restarted.CancelScript(new CancelScriptCommandV2(ticket, 0));
        v2.State.ShouldBe(ScriptStateV2.Pending);
        v2.StopConfirmed.ShouldBeFalse();
        v2.KnownTicketStopConfirmed.ShouldBeFalse();
        v2.StartFenceEpoch.ShouldBeNullOrEmpty();
        ledger.HasLaunchIntent(ticket.TaskId).ShouldBeTrue();
    }

    [Fact]
    public async Task AgentPipeLoss_ReapsDetachedDescendantsBeforePublishingReceiptAndLeavesPeerRunning()
    {
        if (!OperatingSystem.IsLinux()) return;

        var ticket = NewTicket();
        var peer = NewTicket();
        var ledger = new ScriptTombstoneStore(_tombstoneDir);
        ledger.RecordLaunchIntent(ticket.TaskId);
        ledger.RecordLaunchIntent(peer.TaskId);
        using var first = StartDetached(ticket);
        using var second = StartDetached(peer);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var child = await ReadChildAsync(ticket, deadline.Token);
            using var sibling = await ReadChildAsync(peer, deadline.Token);
            var restarted = NewService();
            Cancel(restarted, ticket, v2: true).Confirmed.ShouldBeFalse();

            first.StandardInput.Close();
            await first.WaitForExitAsync(deadline.Token);
            child.HasExited.ShouldBeTrue();
            Cancel(restarted, ticket, v2: true).ShouldBe((true, true));
            sibling.HasExited.ShouldBeFalse();
            ledger.HasLocalProcessGroupExit(peer.TaskId).ShouldBeFalse();
        }
        finally
        {
            first.StandardInput.Close();
            second.StandardInput.Close();
            await second.WaitForExitAsync().WaitAsync(MustReturnWithin);
        }

        Process StartDetached(ScriptTicket scriptTicket)
        {
            var dir = Directory.CreateDirectory(WorkDir(scriptTicket)).FullName;
            var info = new ProcessStartInfo("/bin/bash") { WorkingDirectory = dir, UseShellExecute = false };
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("(setsid /bin/bash -c 'sleep 60 & echo $! > child.tmp; mv child.tmp child.pid' &)");
            return LinuxScriptSupervisor.Start(info, ledger.LocalExitReceiptPath(scriptTicket.TaskId), allowDrainExemption: false);
        }

        static async Task<Process> ReadChildAsync(ScriptTicket scriptTicket, CancellationToken ct)
        {
            var pidFile = Path.Combine(WorkDir(scriptTicket), "child.pid");
            while (!File.Exists(pidFile)) await Task.Delay(20, ct);
            return Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(pidFile, ct)));
        }
    }

    [Fact]
    public void V1Complete_BackgroundChildHoldsStdout_RetainsTicketUntilTheProcessGroupExits()
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService();
        var ticket = StartV1(service, LeakyScript, requireProcessTreeStop: true);
        Thread.Sleep(900);

        var (status, elapsed) = Timed(() => service.CompleteScript(new CompleteScriptCommand(ticket, 0)));

        elapsed.ShouldBeLessThan(MustReturnWithin, "Complete must not wait for the background child to release the pipe");
        status.State.ShouldBe(ProcessState.Pending);
        Directory.Exists(WorkDir(ticket)).ShouldBeTrue();
    }

    [Fact]
    public void V1GetStatus_BackgroundChildHoldsStdout_RemainsRunningUntilTheProcessGroupExits()
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService();
        var ticket = StartV1(service, LeakyScript, requireProcessTreeStop: true);
        Thread.Sleep(900);

        var (status, elapsed) = Timed(() => service.GetStatus(new ScriptStatusRequest(ticket, 0)));

        elapsed.ShouldBeLessThan(MustReturnWithin);
        status.State.ShouldBe(ProcessState.Running);
        status.ExitCode.ShouldBe(0);
        Text(status.Logs).ShouldContain("own-output");
        Text(status.Logs).ShouldNotContain("output truncated");
    }

    [Fact]
    public void NaturalExitPersistence_BackgroundChildHoldsStdout_DoesNotPersistCompleteFromRootExit()
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService();
        var ticket = StartV1(service, LeakyScript, requireProcessTreeStop: true);
        var sw = Stopwatch.StartNew();

        Thread.Sleep(1200);

        sw.Elapsed.ShouldBeLessThan(MustReturnWithin, "the exit callback must not wait for the background child either");
        IsPersistedComplete(ticket).ShouldBeFalse();
        Text(new SequencedLogReader(Path.Combine(WorkDir(ticket), "output.log")).ReadFrom(-1).Select(e => new ProcessOutput(ProcessOutputSource.StdOut, e.Text)).ToList()).ShouldContain("own-output");
    }

    [Fact]
    public void NormalDeployment_V1Complete_BackgroundChildHoldsStdout_ReturnsWithinBoundWithOwnOutputAndTruncationNote()
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService();
        var ticket = StartV1(service, LeakyScript);

        var (status, elapsed) = Timed(() => service.CompleteScript(new CompleteScriptCommand(ticket, 0)));

        elapsed.ShouldBeLessThan(MustReturnWithin, "Normal deployment Complete must not wait for a detached background child");
        status.State.ShouldBe(ProcessState.Complete);
        status.ExitCode.ShouldBe(3);
        Text(status.Logs).ShouldContain("own-output");
        Text(status.Logs).ShouldContain("output truncated");
    }

    [Fact]
    public void NormalDeployment_V1GetStatus_BackgroundChildHoldsStdout_ReportsCompleteWithinBound()
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService();
        var ticket = StartV1(service, LeakyScript);
        Thread.Sleep(900);

        var (status, elapsed) = Timed(() => service.GetStatus(new ScriptStatusRequest(ticket, 0)));

        elapsed.ShouldBeLessThan(MustReturnWithin);
        status.State.ShouldBe(ProcessState.Complete);
        status.ExitCode.ShouldBe(3);
        Text(status.Logs).ShouldContain("own-output");
    }

    [Fact]
    public void NormalDeployment_V2Complete_BackgroundChildHoldsStdout_ReturnsCompletedWithinBound()
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService();
        var ticket = NewTicket();
        service.StartScript(new StartScriptCommandV2 { ScriptTicket = ticket, ScriptBody = LeakyScript, ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(1) });
        Thread.Sleep(900);

        var (complete, elapsed) = Timed(() => service.CompleteScript(new CompleteScriptCommandV2(ticket, 0)));

        elapsed.ShouldBeLessThan(MustReturnWithin);
        complete.Outcome.ShouldBe(CompleteScriptOutcomeV2.Completed);
        complete.FinalStatus!.ExitCode.ShouldBe(3);
        Text(complete.FinalStatus.Logs).ShouldContain("own-output");
    }

    [Fact]
    public void NormalDeployment_NaturalExitPersistence_BackgroundChildHoldsStdout_RecordsCompleteWithinBound()
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService();
        var ticket = StartV1(service, LeakyScript);
        var sw = Stopwatch.StartNew();

        WaitUntil(() => IsPersistedComplete(ticket), TimeSpan.FromSeconds(10));

        sw.Elapsed.ShouldBeLessThan(MustReturnWithin, "Normal deployment natural exit persistence must not wait for a detached background child");
        Text(new SequencedLogReader(Path.Combine(WorkDir(ticket), "output.log")).ReadFrom(-1).Select(e => new ProcessOutput(ProcessOutputSource.StdOut, e.Text)).ToList()).ShouldContain("own-output");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LinuxUpgrade_PersistedCompletionWithoutLaunchIntentOrTreeReceipt_CompletesCleanlyInBothProtocols(bool v2)
    {
        var ticket = NewTicket();
        var workDir = WorkDir(ticket);
        Directory.CreateDirectory(workDir);
        new ScriptStateStore(workDir).Save(new ScriptState
        {
            TicketId = ticket.TaskId,
            Progress = ScriptProgress.Complete,
            ExitCode = 7,
            CreatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow
        });

        var upgraded = NewService();
        upgraded.IsLinuxForTests = () => true;

        if (v2)
        {
            var status = upgraded.GetStatus(new ScriptStatusRequestV2(ticket, 0));
            status.State.ShouldBe(ScriptStateV2.Completed);
            status.ExitCode.ShouldBe(7);

            var complete = upgraded.CompleteScript(new CompleteScriptCommandV2(ticket, 0));
            complete.Outcome.ShouldBe(CompleteScriptOutcomeV2.Completed);
            complete.FinalStatus!.ExitCode.ShouldBe(7);
        }
        else
        {
            var status = upgraded.GetStatus(new ScriptStatusRequest(ticket, 0));
            status.State.ShouldBe(ProcessState.Complete);
            status.ExitCode.ShouldBe(7);

            var complete = upgraded.CompleteScript(new CompleteScriptCommand(ticket, 0));
            complete.State.ShouldBe(ProcessState.Complete);
            complete.ExitCode.ShouldBe(7);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LinuxStrictRunbook_PersistedCompletionWithLaunchIntentAndNoTreeReceipt_RemainsPendingUntilReceiptExists(bool v2)
    {
        var ticket = NewTicket();
        var ledger = new ScriptTombstoneStore(_tombstoneDir);
        ledger.RecordLaunchIntent(ticket.TaskId);

        var workDir = WorkDir(ticket);
        Directory.CreateDirectory(workDir);
        new ScriptStateStore(workDir).Save(new ScriptState
        {
            TicketId = ticket.TaskId,
            Progress = ScriptProgress.Complete,
            ExitCode = 7,
            CreatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow
        });

        var service = NewService();
        service.IsLinuxForTests = () => true;

        AssertCompletePending(service, ticket, v2);

        ledger.RecordLocalProcessGroupExit(ticket.TaskId);

        if (v2)
        {
            var complete = service.CompleteScript(new CompleteScriptCommandV2(ticket, 0));
            complete.Outcome.ShouldBe(CompleteScriptOutcomeV2.Completed);
            complete.FinalStatus!.ExitCode.ShouldBe(7);
        }
        else
        {
            var complete = service.CompleteScript(new CompleteScriptCommand(ticket, 0));
            complete.State.ShouldBe(ProcessState.Complete);
            complete.ExitCode.ShouldBe(7);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreSpawnFailure_WithRequireProcessTreeStop_CleansLaunchIntentFencesTicketAndDoesNotWedgeCancel(bool v2)
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService();
        var ticket = NewTicket();
        var ledger = new ScriptTombstoneStore(_tombstoneDir);
        service.ConfigureUnixStartInfoForTests = _ => throw new IOException("injected pre-spawn failure");

        if (v2)
        {
            Should.Throw<IOException>(() => service.StartScript(new StartScriptCommandV2
            {
                ScriptTicket = ticket,
                ScriptBody = "exit 0",
                RequireProcessTreeStop = true,
                ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(1)
            }));
        }
        else
        {
            Should.Throw<IOException>(() => service.StartScript(new StartScriptCommand(
                ticket, "exit 0", ScriptIsolationLevel.NoIsolation, TimeSpan.FromMinutes(1), null, [], "123", TimeSpan.Zero)
            {
                RequireProcessTreeStop = true
            }));
        }

        ledger.HasLaunchIntent(ticket.TaskId).ShouldBeFalse();
        ledger.IsStartFenced(ticket.TaskId).ShouldBeTrue();
        Directory.Exists(WorkDir(ticket)).ShouldBeFalse();

        var cancel = v2
            ? service.CancelScript(new CancelScriptCommandV2(ticket, 0)).StopConfirmed
            : service.CancelScript(new CancelScriptCommand(ticket, 0)).StopConfirmed;
        cancel.ShouldBeTrue();
    }

    [Fact]
    public void LinuxScriptSupervisor_ResolveSupervisorInvocation_HandlesSymlinkedAppHost()
    {
        if (OperatingSystem.IsWindows()) return;

        var dir = Directory.CreateTempSubdirectory("squid-symlink-apphost-").FullName;
        try
        {
            var assembly = Path.Combine(dir, "Squid.Tentacle.dll");
            var appHost = Path.Combine(dir, "Squid.Tentacle");
            var symlink = Path.Combine(dir, "squid-tentacle-link");
            File.WriteAllText(assembly, string.Empty);
            File.WriteAllText(appHost, string.Empty);
            File.CreateSymbolicLink(symlink, appHost);

            var (fileName, prefixArgs) = LinuxScriptSupervisor.ResolveSupervisorInvocation(symlink, assembly, dotnetHostPath: null);

            fileName.ShouldBe(appHost);
            prefixArgs.ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Drain_ExitedScriptWithBackgroundChild_DoesNotBlockShutdownUntilChildExits()
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService();
        StartV1(service, LeakyScript);
        Thread.Sleep(900);

        var sw = Stopwatch.StartNew();
        await service.WaitForDrainAsync(TimeSpan.FromSeconds(2));

        sw.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(4.5), "shutdown must not be held until the background child exits");
    }

    [Fact]
    public async Task Drain_ExitedScriptWithShortLivedChild_RecordsCompleteOnlyAfterItsTailOutput()
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService(TimeSpan.FromSeconds(5));
        var ticket = StartV1(service, "echo head; sleep 0.3; (sleep 1.5; echo TAIL-MARKER) & exit 0");
        Thread.Sleep(900);

        await service.WaitForDrainAsync(TimeSpan.FromSeconds(5));

        IsPersistedComplete(ticket).ShouldBeTrue();
        var complete = service.CompleteScript(new CompleteScriptCommand(ticket, 0));
        complete.State.ShouldBe(ProcessState.Complete);
        complete.ExitCode.ShouldBe(0);
        Text(complete.Logs).ShouldContain("TAIL-MARKER", customMessage: "the shutdown drain must not record Complete before the final output the script produced");
    }

    [Fact]
    public async Task Drain_ExitedScriptWithShortLivedChild_DoesNotPersistCompleteUntilItsTailProcessExits()
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService(TimeSpan.FromSeconds(5));
        var ticket = StartV1(service, "echo head; sleep 0.3; (sleep 1.5; echo TAIL-MARKER) & exit 0", requireProcessTreeStop: true);
        Thread.Sleep(900);

        IsPersistedComplete(ticket).ShouldBeFalse();
        await service.WaitForDrainAsync(TimeSpan.FromSeconds(5));

        IsPersistedComplete(ticket).ShouldBeTrue();
        var complete = service.CompleteScript(new CompleteScriptCommand(ticket, 0));
        complete.State.ShouldBe(ProcessState.Complete);
        complete.ExitCode.ShouldBe(0);
        Text(complete.Logs).ShouldContain("TAIL-MARKER", customMessage: "the shutdown drain must not record Complete before the final output the script produced");
    }

    [Fact]
    public void V2Complete_BackgroundChildHoldsStdout_DoesNotBlockOtherTicketsInTheSameLockSlot()
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService(TimeSpan.FromSeconds(4));
        var leaky = NewTicket();
        service.StartScript(new StartScriptCommandV2 { ScriptTicket = leaky, ScriptBody = LeakyScript, ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(1) });
        Thread.Sleep(900);
        var sibling = TicketInSameLockSlotAs(leaky);

        var completing = Task.Run(() => service.CompleteScript(new CompleteScriptCommandV2(leaky, 0)));
        Thread.Sleep(500);
        var (_, elapsed) = Timed(() => service.CompleteScript(new CompleteScriptCommandV2(sibling, 0)));

        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1.5), "an unrelated ticket sharing the lock stripe must not wait for the leaky script's output pipe");
        completing.Wait(TimeSpan.FromSeconds(15)).ShouldBeTrue();
    }

    [Fact]
    public void V2DuplicateStart_BackgroundChildHoldsStdout_DoesNotBlockOtherTicketsInTheSameLockSlot()
    {
        if (OperatingSystem.IsWindows()) return;

        AssertSameStripeTicketUnaffectedBy(StartLeakyV2AndWaitForExit, (service, leaky) => service.StartScript(leaky));
    }

    [Fact]
    public void V2CancelOfSelfExitedScript_BackgroundChildHoldsStdout_DoesNotBlockOtherTicketsInTheSameLockSlot()
    {
        if (OperatingSystem.IsWindows()) return;

        AssertSameStripeTicketUnaffectedBy(StartLeakyV2AndWaitForExit, (service, leaky) => service.CancelScript(new CancelScriptCommandV2(leaky.ScriptTicket, 0)));
    }

    [Fact]
    public void V2CompleteAndCancel_BackgroundChildHoldsStdout_ReturnWithinBound()
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService();
        var completed = NewTicket();
        var cancelled = NewTicket();
        service.StartScript(new StartScriptCommandV2 { ScriptTicket = completed, ScriptBody = LeakyScript, ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(1) });
        service.StartScript(new StartScriptCommandV2 { ScriptTicket = cancelled, ScriptBody = "echo own-output; (sleep 8 &); sleep 60", ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(1) });
        Thread.Sleep(900);

        var (complete, completeElapsed) = Timed(() => service.CompleteScript(new CompleteScriptCommandV2(completed, 0)));
        var (cancel, cancelElapsed) = Timed(() => service.CancelScript(new CancelScriptCommandV2(cancelled, 0)));

        completeElapsed.ShouldBeLessThan(MustReturnWithin);
        complete.Outcome.ShouldBe(CompleteScriptOutcomeV2.Completed);
        complete.FinalStatus!.ExitCode.ShouldBe(3);
        Text(complete.FinalStatus.Logs).ShouldContain("own-output");
        cancelElapsed.ShouldBeLessThan(MustReturnWithin);
        cancel.State.ShouldBe(ScriptStateV2.Completed);
        cancel.ExitCode.ShouldBe(ScriptExitCodes.Canceled);
    }

    [Fact]
    public void V2CompleteAndCancel_WithStrictStopProof_BackgroundChildHoldsStdout_ReturnWithinBound()
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService();
        var completed = NewTicket();
        var cancelled = NewTicket();
        service.StartScript(new StartScriptCommandV2 { ScriptTicket = completed, ScriptBody = LeakyScript, RequireProcessTreeStop = true, ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(1) });
        service.StartScript(new StartScriptCommandV2 { ScriptTicket = cancelled, ScriptBody = "echo own-output; (sleep 8 &); sleep 60", RequireProcessTreeStop = true, ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(1) });
        Thread.Sleep(900);

        var (complete, completeElapsed) = Timed(() => service.CompleteScript(new CompleteScriptCommandV2(completed, 0)));
        var (cancel, cancelElapsed) = Timed(() => service.CancelScript(new CancelScriptCommandV2(cancelled, 0)));

        completeElapsed.ShouldBeLessThan(MustReturnWithin);
        complete.Outcome.ShouldBe(CompleteScriptOutcomeV2.NotYetComplete);
        cancelElapsed.ShouldBeLessThan(MustReturnWithin);
        cancel.State.ShouldBe(ScriptStateV2.Completed);
    }

    [Fact]
    public void V2DuplicateStart_ScriptExitsAfterThePreLockDrain_ReportsRunningInsteadOfDrainingUnderTheLock()
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService(TimeSpan.FromSeconds(4));
        using var script = new LeakyScriptOnCue();
        var command = new StartScriptCommandV2 { ScriptTicket = NewTicket(), ScriptBody = script.Body, ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(1) };
        var sibling = TicketInSameLockSlotAs(command.ScriptTicket);
        service.StartScript(command);

        // The script is still running during the pre-lock drain (a no-op), then exits and leaves its pipe held before the lock is taken.
        using var aboutToLock = new ManualResetEventSlim();
        service.AfterPreLockDrainHookForTests = () => { script.ExitAndWait(); aboutToLock.Set(); };
        var duplicate = OnItsOwnThread(() => service.StartScript(command));

        aboutToLock.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        Thread.Sleep(300);
        var (_, elapsed) = Timed(() => service.CompleteScript(new CompleteScriptCommandV2(sibling, 0)));

        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1.5), "a script that exits inside the lock window must not be drained under the ticket lock");
        duplicate.Wait(TimeSpan.FromSeconds(15)).ShouldBeTrue();
        duplicate.Result.State.ShouldBe(ScriptStateV2.Running, "without the drain the output may be incomplete, so the script is not reported finished yet");
    }

    [Fact]
    public void V2ConcurrentCancels_SecondSkipsTheKillAndTheScriptExitsLeavingAChild_DoNotDrainUnderTheTicketLock()
    {
        if (OperatingSystem.IsWindows()) return;

        var service = NewService(TimeSpan.FromSeconds(4));
        using var script = new LeakyScriptOnCue();
        var command = new StartScriptCommandV2 { ScriptTicket = NewTicket(), ScriptBody = script.Body, ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(1) };
        var sibling = TicketInSameLockSlotAs(command.ScriptTicket);
        service.StartScript(command);
        using var firstFlagged = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();

        // The first cancel owns the stop. The second must return without draining or confirming it.
        service.AfterCancelFlaggedHookForTests = () => { service.AfterCancelFlaggedHookForTests = null; firstFlagged.Set(); releaseFirst.Wait(TimeSpan.FromSeconds(20)); };
        var first = OnItsOwnThread(() => service.CancelScript(new CancelScriptCommandV2(command.ScriptTicket, 0)));
        firstFlagged.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        try
        {
            var (second, elapsed) = Timed(() => service.CancelScript(new CancelScriptCommandV2(command.ScriptTicket, 0)));
            second.State.ShouldBe(ScriptStateV2.Pending);
            second.StopConfirmed.ShouldBeFalse();
            elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1.5));
            var (_, siblingElapsed) = Timed(() => service.CompleteScript(new CompleteScriptCommandV2(sibling, 0)));
            siblingElapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1.5));
        }
        finally
        {
            releaseFirst.Set();
        }
        first.Wait(TimeSpan.FromSeconds(20)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyFenceWithoutExitEvidence_IsNotPromotedToVerifiedStop(bool v2)
    {
        var service = NewService();
        var ticket = NewTicket();
        var ledger = new ScriptTombstoneStore(_tombstoneDir);
        ledger.FenceStart(ticket.TaskId);

        Cancel(service, ticket, v2).ShouldBe((false, false));
        ledger.IsStartFenced(ticket.TaskId).ShouldBeTrue();
        ledger.ReadConfirmedStartFence(ticket.TaskId).ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_ConfirmsTheBackgroundChildExitedEvenAfterTheMainScriptExited(bool v2)
    {
        if (!OperatingSystem.IsLinux()) return;

        var service = NewService();
        var ticket = NewTicket();
        const string body = """
            (setsid /bin/bash -c 'sleep 60 </dev/null >/dev/null 2>&1 & echo $! > child.tmp; mv child.tmp child.pid' &)
            exit 0
            """;
        if (v2)
            service.StartScript(new StartScriptCommandV2 { ScriptTicket = ticket, ScriptBody = body, RequireProcessTreeStop = true, ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(1) });
        else
            service.StartScript(new StartScriptCommand(ticket, body, ScriptIsolationLevel.NoIsolation, TimeSpan.FromMinutes(1), null, [], null, TimeSpan.Zero) { RequireProcessTreeStop = true });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!File.Exists(Path.Combine(WorkDir(ticket), "child.pid")))
            await Task.Delay(20, deadline.Token);

        await Task.Delay(300);

        using var child = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(WorkDir(ticket), "child.pid"))));
        try
        {
            child.HasExited.ShouldBeFalse();
            AssertCompletePending(service, ticket, v2);
            var restarted = NewService();
            Cancel(restarted, ticket, v2).Confirmed.ShouldBeFalse();
            Cancel(service, ticket, v2).ShouldBe((true, true));
            child.HasExited.ShouldBeTrue();
            restarted.CancelScript(new CancelScriptCommand(ticket, 0)).KnownTicketStopConfirmed.ShouldBeTrue();
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteRacingCancel_DoesNotReleaseWorkspaceBeforeTheGroupStopIsConfirmed(bool v2)
    {
        if (!OperatingSystem.IsLinux()) return;

        var service = NewService();
        var ticket = NewTicket();
        const string body = """
            (setsid /bin/bash -c 'sleep 60 </dev/null >/dev/null 2>&1 & echo $! > child.tmp; mv child.tmp child.pid' &)
            exit 0
            """;
        if (v2)
            service.StartScript(new StartScriptCommandV2 { ScriptTicket = ticket, ScriptBody = body, RequireProcessTreeStop = true, ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(1) });
        else
            service.StartScript(new StartScriptCommand(ticket, body, ScriptIsolationLevel.NoIsolation, TimeSpan.FromMinutes(1), null, [], null, TimeSpan.Zero) { RequireProcessTreeStop = true });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!File.Exists(Path.Combine(WorkDir(ticket), "child.pid")))
            await Task.Delay(20, deadline.Token);

        using var child = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(Path.Combine(WorkDir(ticket), "child.pid"), deadline.Token)));
        var ledger = new ScriptTombstoneStore(_tombstoneDir);
        AssertCompletePending(service, ticket, v2);

        using var cancelFlagged = new ManualResetEventSlim();
        using var allowStop = new ManualResetEventSlim();
        service.AfterCancelFlaggedHookForTests = () =>
        {
            service.AfterCancelFlaggedHookForTests = null;
            cancelFlagged.Set();
            allowStop.Wait(TimeSpan.FromSeconds(10));
        };

        var cancel = Task.Run(() => Cancel(service, ticket, v2));
        try
        {
            cancelFlagged.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();
            AssertCompletePending(service, ticket, v2);
            Directory.Exists(WorkDir(ticket)).ShouldBeTrue();
            ledger.HasLaunchIntent(ticket.TaskId).ShouldBeTrue();
            child.HasExited.ShouldBeFalse();
        }
        finally
        {
            allowStop.Set();
        }

        (await cancel.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe((true, true));
        Directory.Exists(WorkDir(ticket)).ShouldBeFalse();
        ledger.HasLaunchIntent(ticket.TaskId).ShouldBeFalse();
        ledger.HasKnownLocalTicketStop(ticket.TaskId).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedStopConfirmation_RetainsTicketWorkspaceAndLaunchIntent(bool v2)
    {
        if (!OperatingSystem.IsLinux()) return;

        var service = NewService();
        var ticket = NewTicket();
        const string body = "sleep 60 >/dev/null 2>&1 & echo $! > child.pid; exit 0";
        if (v2)
            service.StartScript(new StartScriptCommandV2 { ScriptTicket = ticket, ScriptBody = body, RequireProcessTreeStop = true, ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(1) });
        else
            service.StartScript(new StartScriptCommand(ticket, body, ScriptIsolationLevel.NoIsolation, TimeSpan.FromMinutes(1), null, [], null, TimeSpan.Zero) { RequireProcessTreeStop = true });

        var deadline = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(WorkDir(ticket), "child.pid")) && deadline.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(20);

        using var child = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(WorkDir(ticket), "child.pid"))));
        var ledger = new ScriptTombstoneStore(_tombstoneDir);
        service.StopProcessForTests = _ => throw new IOException("injected kill failure");
        Cancel(service, ticket, v2).ShouldBe((false, false));
        AssertCompletePending(service, ticket, v2);
        Directory.Exists(WorkDir(ticket)).ShouldBeTrue();
        ledger.HasLaunchIntent(ticket.TaskId).ShouldBeTrue();
        child.HasExited.ShouldBeFalse();
        service.StopProcessForTests = null;

        Cancel(service, ticket, v2).ShouldBe((true, true));
        ledger.HasLaunchIntent(ticket.TaskId).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancelAfterNaturalCompleteAndRestart_UsesGroupReceiptForTheKnownTicket(bool v2)
    {
        if (!OperatingSystem.IsLinux()) return;

        var service = NewService();
        var ticket = NewTicket();
        const string body = "echo finished; exit 7";
        if (v2)
        {
            service.StartScript(new StartScriptCommandV2 { ScriptTicket = ticket, ScriptBody = body, RequireProcessTreeStop = true, ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(1) });
            var complete = service.CompleteScript(new CompleteScriptCommandV2(ticket, 0));
            complete.Outcome.ShouldBe(CompleteScriptOutcomeV2.Completed);
            complete.FinalStatus!.ExitCode.ShouldBe(7);
        }
        else
        {
            service.StartScript(new StartScriptCommand(ticket, body, ScriptIsolationLevel.NoIsolation, TimeSpan.FromMinutes(1), null, [], null, TimeSpan.Zero) { RequireProcessTreeStop = true });
            service.CompleteScript(new CompleteScriptCommand(ticket, 0)).ExitCode.ShouldBe(7);
        }

        Directory.Exists(WorkDir(ticket)).ShouldBeFalse();
        Cancel(NewService(), ticket, v2).ShouldBe((true, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MacOS_NormalDeploymentCancel_ReleasesIsolationMutexWithoutClaimingStopProof(bool v2)
    {
        if (!OperatingSystem.IsMacOS()) return;

        var service = NewService();
        var ticket = NewTicket();
        var followUp = NewTicket();
        var mutexName = $"macos-cancel-mutex-{Guid.NewGuid():N}";

        if (v2)
        {
            service.StartScript(new StartScriptCommandV2
            {
                ScriptTicket = ticket,
                ScriptBody = "echo running; sleep 60",
                TaskId = "42",
                Isolation = ScriptIsolationLevel.FullIsolation,
                IsolationMutexName = mutexName,
                ScriptIsolationMutexTimeout = TimeSpan.FromSeconds(5)
            });

            var cancelled = service.CancelScript(new CancelScriptCommandV2(ticket, 0));
            cancelled.State.ShouldBe(ScriptStateV2.Completed);
            cancelled.ExitCode.ShouldBe(ScriptExitCodes.Canceled);
            cancelled.StopConfirmed.ShouldBeFalse();
            cancelled.KnownTicketStopConfirmed.ShouldBeFalse();
        }
        else
        {
            service.StartScript(new StartScriptCommand(
                ticket, "echo running; sleep 60", ScriptIsolationLevel.FullIsolation,
                TimeSpan.FromSeconds(5), mutexName, [], "42", TimeSpan.Zero));

            var cancelled = service.CancelScript(new CancelScriptCommand(ticket, 0));
            cancelled.State.ShouldBe(ProcessState.Complete);
            cancelled.ExitCode.ShouldBe(ScriptExitCodes.Canceled);
            cancelled.StopConfirmed.ShouldBeFalse();
            cancelled.KnownTicketStopConfirmed.ShouldBeFalse();
        }

        // The cancelled script must have released ScriptIsolationMutex so the next deployment does not deadlock.
        var next = service.StartScript(new StartScriptCommand(
            followUp, "echo after-cancel; exit 0", ScriptIsolationLevel.FullIsolation,
            TimeSpan.FromSeconds(2), mutexName, [], "43", TimeSpan.FromSeconds(5)));
        next.State.ShouldBe(ProcessState.Complete);
        next.ExitCode.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MacOS_AfterRestartWithLaunchIntentAndPersistedCompletion_DoesNotWedgeGetStatusOrComplete(bool v2)
    {
        if (!OperatingSystem.IsMacOS()) return;

        var ticket = NewTicket();
        var ledger = new ScriptTombstoneStore(_tombstoneDir);
        ledger.RecordLaunchIntent(ticket.TaskId);

        var workDir = WorkDir(ticket);
        Directory.CreateDirectory(workDir);
        new ScriptStateStore(workDir).Save(new ScriptState
        {
            TicketId = ticket.TaskId,
            Progress = ScriptProgress.Complete,
            ExitCode = 7,
            CreatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow
        });

        var restarted = NewService();
        if (v2)
        {
            var status = restarted.GetStatus(new ScriptStatusRequestV2(ticket, 0));
            status.State.ShouldBe(ScriptStateV2.Completed);
            status.ExitCode.ShouldBe(7);

            var complete = restarted.CompleteScript(new CompleteScriptCommandV2(ticket, 0));
            complete.Outcome.ShouldBe(CompleteScriptOutcomeV2.Completed);
            complete.FinalStatus!.ExitCode.ShouldBe(7);
        }
        else
        {
            var status = restarted.GetStatus(new ScriptStatusRequest(ticket, 0));
            status.State.ShouldBe(ProcessState.Complete);
            status.ExitCode.ShouldBe(7);

            var complete = restarted.CompleteScript(new CompleteScriptCommand(ticket, 0));
            complete.State.ShouldBe(ProcessState.Complete);
            complete.ExitCode.ShouldBe(7);
        }

        ledger.HasLaunchIntent(ticket.TaskId).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WindowsCrashRecovery_CancelAfterPreviousOwnerDied_ConfirmsKnownTicketStop(bool v2)
    {
        var ticket = NewTicket();
        var ledger = new ScriptTombstoneStore(_tombstoneDir);
        var crashedEpoch = Guid.NewGuid().ToString("N");
        var restartedEpoch = Guid.NewGuid().ToString("N");

        ledger.RecordLaunchIntent(ticket.TaskId);
        ledger.RecordWindowsJobOwner(ticket.TaskId, crashedEpoch, int.MaxValue, DateTimeOffset.UtcNow - TimeSpan.FromHours(1));

        var restarted = NewService();
        restarted.IsWindowsForTests = () => true;
        restarted.ProcessEpochOverrideForTests = restartedEpoch;

        Cancel(restarted, ticket, v2).ShouldBe((true, true));
        ledger.HasLaunchIntent(ticket.TaskId).ShouldBeFalse();
        ledger.ReadWindowsJobOwner(ticket.TaskId).ShouldBeNull();
        ledger.HasKnownLocalTicketStop(ticket.TaskId).ShouldBeTrue();

        var secondRestart = NewService();
        secondRestart.IsWindowsForTests = () => true;
        secondRestart.ProcessEpochOverrideForTests = Guid.NewGuid().ToString("N");
        Cancel(secondRestart, ticket, !v2).ShouldBe((true, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WindowsCrashRecovery_CancelWhileSameEpochOrLiveOwnerHoldsJob_RemainsPendingUntilOwnerExits(bool v2)
    {
        if (OperatingSystem.IsWindows()) return;

        var ticket = NewTicket();
        var ledger = new ScriptTombstoneStore(_tombstoneDir);
        var ownerEpoch = Guid.NewGuid().ToString("N");

        using var liveOwner = Process.Start(new ProcessStartInfo("/bin/sleep", "30") { UseShellExecute = false })!;
        try
        {
            ledger.RecordLaunchIntent(ticket.TaskId);
            ledger.RecordWindowsJobOwner(ticket.TaskId, ownerEpoch, liveOwner.Id, liveOwner.StartTime.ToUniversalTime());

            // Same process epoch (e.g. second service instance in same process) cannot claim KillOnJobClose.
            var sameProcess = NewService();
            sameProcess.IsWindowsForTests = () => true;
            sameProcess.ProcessEpochOverrideForTests = ownerEpoch;
            Cancel(sameProcess, ticket, v2).ShouldBe((false, false));

            // Different epoch while previous owner process is still alive also cannot claim KillOnJobClose yet.
            var overlappingRestart = NewService();
            overlappingRestart.IsWindowsForTests = () => true;
            overlappingRestart.ProcessEpochOverrideForTests = Guid.NewGuid().ToString("N");
            Cancel(overlappingRestart, ticket, v2).ShouldBe((false, false));

            // Once the previous owner dies, Windows closes its KillOnJobClose job handle -> confirmed stop.
            liveOwner.Kill();
            liveOwner.WaitForExit(5000).ShouldBeTrue();

            Cancel(overlappingRestart, ticket, v2).ShouldBe((true, true));
        }
        finally
        {
            if (!liveOwner.HasExited) liveOwner.Kill();
        }
    }

    private static void AssertCompletePending(LocalScriptService service, ScriptTicket ticket, bool v2)
    {
        if (v2)
            service.CompleteScript(new CompleteScriptCommandV2(ticket, 0)).Outcome.ShouldBe(CompleteScriptOutcomeV2.NotYetComplete);
        else
            service.CompleteScript(new CompleteScriptCommand(ticket, 0)).State.ShouldBe(ProcessState.Pending);
    }

    private static (bool Confirmed, bool Known) Cancel(LocalScriptService service, ScriptTicket ticket, bool v2)
    {
        if (v2)
        {
            var status = service.CancelScript(new CancelScriptCommandV2(ticket, 0));
            status.State.ShouldBe(status.StopConfirmed ? ScriptStateV2.Completed : ScriptStateV2.Pending);
            return (status.StopConfirmed, status.KnownTicketStopConfirmed);
        }

        var legacy = service.CancelScript(new CancelScriptCommand(ticket, 0));
        legacy.State.ShouldBe(legacy.StopConfirmed ? ProcessState.Complete : ProcessState.Pending);
        return (legacy.StopConfirmed, legacy.KnownTicketStopConfirmed);
    }

    // On a busy machine a pool thread can come seconds late.
    private static Task<T> OnItsOwnThread<T>(Func<T> action) => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>A script that runs until it is told to exit, and then leaves a child that holds its stdout. It gives up by itself after a while, so a failed test leaves nothing behind.</summary>
    private sealed class LeakyScriptOnCue : IDisposable
    {
        private readonly string _cue = Path.Combine(Path.GetTempPath(), $"squid-drain-cue-{Guid.NewGuid():N}");

        private string PidFile => _cue + ".pid";

        public string Body => $"echo $$ > '{PidFile}'; echo own-output; for i in $(seq 1 600); do [ -e '{_cue}' ] && break; sleep 0.05; done; sleep 8 & exit 3";

        public void ExitAndWait()
        {
            WaitUntil(() => File.Exists(PidFile) && File.ReadAllText(PidFile).EndsWith('\n'), TimeSpan.FromSeconds(10), "the script did not start");

            var pid = int.Parse(File.ReadAllText(PidFile));
            File.WriteAllText(_cue, string.Empty);

            WaitUntil(() => IsGone(pid), TimeSpan.FromSeconds(10), $"the script (pid {pid}) did not exit after its cue");
        }

        private static bool IsGone(int pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);

                return false;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }

        public void Dispose()
        {
            File.Delete(_cue);
            File.Delete(PidFile);
        }
    }

    private StartScriptCommandV2 StartLeakyV2AndWaitForExit(LocalScriptService service)
    {
        var command = new StartScriptCommandV2 { ScriptTicket = NewTicket(), ScriptBody = LeakyScript, ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(1) };
        service.StartScript(command);
        Thread.Sleep(900);

        return command;
    }

    // The script has exited but a background child still holds its stdout; `operation` runs on a thread while a sibling ticket in the same lock stripe is completed.
    private void AssertSameStripeTicketUnaffectedBy(Func<LocalScriptService, StartScriptCommandV2> startLeaky, Func<LocalScriptService, StartScriptCommandV2, ScriptStatusResponseV2> operation)
    {
        var service = NewService(TimeSpan.FromSeconds(4));
        var leaky = startLeaky(service);
        var sibling = TicketInSameLockSlotAs(leaky.ScriptTicket);

        var running = Task.Run(() => operation(service, leaky));
        Thread.Sleep(500);
        var (_, elapsed) = Timed(() => service.CompleteScript(new CompleteScriptCommandV2(sibling, 0)));

        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1.5), "an unrelated ticket sharing the lock stripe must not wait for the leaky script's output pipe");
        running.Wait(TimeSpan.FromSeconds(15)).ShouldBeTrue();
        running.Result.State.ShouldBe(ScriptStateV2.Completed, "the drain happens before the lock, so the operation still reports the finished script (with its final output) rather than a premature Running");
        running.Result.ExitCode.ShouldBe(3);
        Text(running.Result.Logs).ShouldContain("own-output");
    }

    [Fact]
    public void NormalScript_V1AndV2Status_CompleteImmediatelyAfterExitWithoutTruncationNote()
    {
        if (OperatingSystem.IsWindows()) return;

        // Bound is far above the asserted latency: a missing end-of-stream callback makes every normal script wait the whole bound.
        var service = NewService(TimeSpan.FromSeconds(4));
        var v1 = StartV1(service, "echo plain-output; exit 0");
        var v2 = new StartScriptCommandV2 { ScriptTicket = NewTicket(), ScriptBody = "echo plain-output; exit 0", ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(1) };
        service.StartScript(v2);
        Thread.Sleep(700);

        var (v1Status, v1Elapsed) = Timed(() => service.GetStatus(new ScriptStatusRequest(v1, 0)));

        v1Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2), "a script with no background child reaches EOF at once and must not wait for the drain bound");

        var (v2Status, v2Elapsed) = Timed(() => service.GetStatus(new ScriptStatusRequestV2(v2.ScriptTicket, 0)));

        v2Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
        v1Status.State.ShouldBe(ProcessState.Complete);
        v2Status.State.ShouldBe(ScriptStateV2.Completed);
        Text(v1Status.Logs).ShouldContain("plain-output");
        Text(v1Status.Logs).ShouldNotContain("output truncated");
        Text(v2Status.Logs).ShouldNotContain("output truncated");
    }

    private static string Text(IEnumerable<ProcessOutput> logs) => string.Join("\n", logs.Select(l => l.Text));

    private LocalScriptService NewService(TimeSpan? bound = null)
    {
        var service = new LocalScriptService(new ScriptStateStoreFactory(), null, new ScriptTombstoneStore(_tombstoneDir)) { OutputDrainTimeout = bound ?? Bound };
        _services.Add(service);
        return service;
    }

    private ScriptTicket NewTicket()
    {
        var ticket = new ScriptTicket(Guid.NewGuid().ToString("N"));
        _tickets.Add(ticket.TaskId);
        return ticket;
    }

    private ScriptTicket TicketInSameLockSlotAs(ScriptTicket ticket)
    {
        var stripes = new TicketLockStripes();

        while (true)
        {
            var candidate = NewTicket();

            if (ReferenceEquals(stripes.For(candidate.TaskId), stripes.For(ticket.TaskId)) && candidate.TaskId != ticket.TaskId) return candidate;
        }
    }

    private ScriptTicket StartV1(LocalScriptService service, string body, bool requireProcessTreeStop = false)
    {
        var ticket = NewTicket();
        service.StartScript(new StartScriptCommand(ticket, body, ScriptIsolationLevel.NoIsolation, TimeSpan.FromMinutes(5), null, Array.Empty<string>(), null, TimeSpan.Zero)
        {
            RequireProcessTreeStop = requireProcessTreeStop
        });

        return ticket;
    }

    private static (T Result, TimeSpan Elapsed) Timed<T>(Func<T> action)
    {
        var sw = Stopwatch.StartNew();
        var result = action();

        return (result, sw.Elapsed);
    }

    private static string WorkDir(ScriptTicket ticket) => Path.Combine(Path.GetTempPath(), $"squid-tentacle-{ticket.TaskId}");

    private static bool IsPersistedComplete(ScriptTicket ticket)
    {
        try { return new ScriptStateStore(WorkDir(ticket)).Load().IsComplete(); }
        catch { return false; }
    }

    private static void WaitUntil(Func<bool> condition, TimeSpan limit, string missed = "persisted Complete state was not observed")
    {
        var sw = Stopwatch.StartNew();

        while (!condition())
        {
            if (sw.Elapsed > limit) throw new TimeoutException(missed);

            Thread.Sleep(5);
        }
    }

    public void Dispose()
    {
        var cleaner = NewService();

        foreach (var id in _tickets)
        {
            try { cleaner.CancelScript(new CancelScriptCommand(new ScriptTicket(id), 0)); } catch { }
            try { if (Directory.Exists(WorkDir(new ScriptTicket(id)))) Directory.Delete(WorkDir(new ScriptTicket(id)), recursive: true); } catch { }
        }

        try { if (Directory.Exists(_tombstoneDir)) Directory.Delete(_tombstoneDir, recursive: true); } catch { }
    }
}
