using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using k8s.Models;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Kubernetes;
using Squid.Tentacle.ScriptExecution;
using Squid.Tentacle.ScriptExecution.V2;
using Squid.Tentacle.Tests.Health;

namespace Squid.Tentacle.Tests.ScriptExecution;

/// <summary>
/// Fidelity tier: MEDIUM-MOCK — the real <see cref="ScriptPodService"/> over a mocked Kubernetes API. V1 Start, V2 Start and a script leaving the
/// pending queue share ONE launch path: it decides launch-or-queue under the ticket lock, marks the ticket in flight while its pod is created, owns
/// the isolation mutex until the launch ends, and honours a Cancel that met the launch. Each interleaving is driven by a hook or a parked Kubernetes
/// call; a racing call that the fix makes wait on the ticket lock runs on its own thread and is observed blocked (never a timed sleep). Every wait is bounded.
/// </summary>
[Collection(TentacleMetricsCollection.Name)]
public class ScriptPodServiceOneLaunchPathTests : IDisposable
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    private readonly TentacleSettings _tentacleSettings;
    private readonly KubernetesSettings _kubernetesSettings;
    private readonly Mock<IKubernetesPodOperations> _ops = new();
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), $"squid-pod-onelaunch-{Guid.NewGuid():N}");

    public ScriptPodServiceOneLaunchPathTests()
    {
        DiskSpaceChecker.Enabled = false;
        Directory.CreateDirectory(_workspace);

        _tentacleSettings = new TentacleSettings { WorkspacePath = _workspace };
        _kubernetesSettings = new KubernetesSettings
        {
            TentacleNamespace = "test-ns",
            ScriptPodImage = "test-image@sha256:abc123def456789012345678901234567890123456789012345678901234aa77",
            ScriptPodServiceAccount = "test-sa",
            ScriptPodTimeoutSeconds = 60,
            ScriptPodCpuRequest = "25m",
            ScriptPodMemoryRequest = "100Mi",
            ScriptPodCpuLimit = "500m",
            ScriptPodMemoryLimit = "512Mi",
            PvcClaimName = "test-pvc"
        };

        _ops.Setup(o => o.CreatePod(It.IsAny<V1Pod>(), It.IsAny<string>())).Returns((V1Pod pod, string ns) => pod);
        _ops.Setup(o => o.ListPods(It.IsAny<string>(), It.IsAny<string>())).Returns(new V1PodList { Items = new List<V1Pod>() });
        _ops.Setup(o => o.ReadPodLog(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime?>())).Returns(() => new MemoryStream());
        _ops.SetupTermination("Running");
    }

    [Theory]
    [InlineData("V1", "V1")]
    [InlineData("V1", "V2")]
    [InlineData("V2", "V1")]
    [InlineData("V2", "V2")]
    public void StrictQueuedCancel_FencesDelayedStartAcrossEvictionAndRestart(string startVersion, string cancelVersion)
    {
        var service = NewService();
        var holder = NewCommand(ScriptIsolationLevel.FullIsolation, "queued-stop");
        var queued = NewCommand(ScriptIsolationLevel.FullIsolation, "queued-stop", requireProcessTreeStop: true);
        service.StartScript(holder).State.ShouldBe(ScriptStateV2.Running);
        Start(service, startVersion, queued).ShouldBe(ProcessState.Pending);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (cancelVersion == "V1")
            {
                var v1 = service.CancelScript(new CancelScriptCommand(queued.ScriptTicket, 0));
                v1.State.ShouldBe(ProcessState.Complete);
                v1.ExitCode.ShouldBe(ScriptExitCodes.Canceled);
                v1.StopConfirmed.ShouldBeTrue();
                v1.KnownTicketStopConfirmed.ShouldBeTrue();
                continue;
            }

            var result = service.CancelScript(new CancelScriptCommandV2(queued.ScriptTicket, 0) { FenceUnknownTicket = true });
            result.State.ShouldBe(ScriptStateV2.Completed);
            result.ExitCode.ShouldBe(ScriptExitCodes.Canceled);
            result.StopConfirmed.ShouldBeTrue();
            result.KnownTicketStopConfirmed.ShouldBeTrue();
        }

        service.PendingScripts.ContainsKey(queued.ScriptTicket.TaskId).ShouldBeFalse();
        service.MutexLocks.ContainsKey(holder.ScriptTicket.TaskId).ShouldBeTrue();
        service.CancelScript(new CancelScriptCommandV2(holder.ScriptTicket, 0));
        service.EvictStaleTerminalResults(TimeSpan.Zero);
        Start(service, startVersion, queued).ShouldBe(ProcessState.Complete);
        Start(NewService(), cancelVersion, queued).ShouldBe(ProcessState.Complete);
        WasCreated(queued).ShouldBeFalse();
    }

    // ── a Start that ends up queued must not lose a Cancel that arrived during it ──

    [Theory]
    [InlineData("V1")]
    [InlineData("V2")]
    public void CancelV1_ArrivesWhileAStartIsDecidingToQueue_TheQueuedScriptIsCancelled_AndNeverLaunches(string startVersion)
    {
        var service = NewService();
        var holder = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        var queued = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        service.StartScript(holder).State.ShouldBe(ScriptStateV2.Running);
        RacingCall? cancel = null;

        service.StartAdmissionHookForTests = () =>
        {
            service.StartAdmissionHookForTests = null;
            cancel = RacingCall.Run(() => service.CancelScript(new CancelScriptCommand(queued.ScriptTicket, 0)));
        };

        // The racing Cancel runs to its end the moment the Start leaves the lock: by then the script must already be in the queue for it to find.
        service.AfterStartDecisionHookForTests = () =>
        {
            service.AfterStartDecisionHookForTests = null;
            cancel!.Join();
        };

        var started = Start(service, startVersion, queued);
        service.CancelScript(new CancelScriptCommandV2(holder.ScriptTicket, 0));

        started.ShouldBe(ProcessState.Pending, "the mutex is held by the holder, so the Start queues the script");
        service.PendingScripts.ContainsKey(queued.ScriptTicket.TaskId).ShouldBeFalse("the Cancel must take the queued script out of the queue");
        service.IsRunningScript(queued.ScriptTicket.TaskId).ShouldBeFalse();
        _ops.Verify(o => o.CreatePod(It.Is<V1Pod>(p => p.Metadata.Name == PodOf(queued)), It.IsAny<string>()), Times.Never, "a Cancel answered Canceled must not be followed by the script's pod being created");
    }

    [Fact]
    public void StartV2_QueuedScriptCancelledByV1RightAfterTheStartDecided_AnswersPending_NeverCompleted()
    {
        var service = NewService();
        var holder = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        var queued = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        service.StartScript(holder).State.ShouldBe(ScriptStateV2.Running);

        service.AfterStartDecisionHookForTests = () =>
        {
            service.AfterStartDecisionHookForTests = null;
            service.CancelScript(new CancelScriptCommand(queued.ScriptTicket, 0)).ExitCode.ShouldBe(ScriptExitCodes.Canceled);
        };

        var started = service.StartScript(queued);

        started.State.ShouldBe(ScriptStateV2.Pending, "the script was queued, not run: answering Completed(0) would report a script that never ran as a success");
    }

    // ── a V1 Start owns its launch: a V1 Cancel during pod creation must not release the launcher's mutex ──

    [Fact]
    public async Task CancelV1_DuringAV1StartsPodCreation_LeavesTheMutexToTheLauncher_ThenCancelsThePod_AndOnlyThenLaunchesTheNextScript()
    {
        var service = NewService();
        var launching = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        var next = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        var parked = ParkPodCreate(PodOf(launching));
        var starting = Task.Run(() => service.StartScript(ScriptV2Mapping.ToV1(launching)));
        parked.Entered.Wait(WaitLimit).ShouldBeTrue("the V1 Start must reach pod creation");
        service.StartScript(ScriptV2Mapping.ToV1(next)).State.ShouldBe(ProcessState.Pending);

        var canceled = service.CancelScript(new CancelScriptCommand(launching.ScriptTicket, 0));
        canceled.State.ShouldBe(ProcessState.Complete);
        canceled.ExitCode.ShouldBe(ScriptExitCodes.Canceled);
        canceled.StopConfirmed.ShouldBeFalse();

        service.MutexLocks.ContainsKey(launching.ScriptTicket.TaskId).ShouldBeTrue("only the launcher may release the isolation mutex it is launching under");
        _ops.Verify(o => o.CreatePod(It.Is<V1Pod>(p => p.Metadata.Name == PodOf(next)), It.IsAny<string>()), Times.Never, "the next script must not start beside a pod still being created");

        parked.Release.Set();
        var started = await starting.WaitAsync(WaitLimit);

        started.ExitCode.ShouldBe(ScriptExitCodes.Canceled, "the launcher honours the Cancel that met its launch");
        service.GetStatus(new ScriptStatusRequest(launching.ScriptTicket, 0)).ExitCode.ShouldBe(ScriptExitCodes.Canceled);
        service.IsRunningScript(launching.ScriptTicket.TaskId).ShouldBeFalse();
        _ops.Verify(o => o.DeletePod(PodOf(launching), "test-ns", It.IsAny<int?>(), It.IsAny<string>()), Times.Once);
        _ops.Verify(o => o.CreatePod(It.Is<V1Pod>(p => p.Metadata.Name == PodOf(next)), It.IsAny<string>()), Times.Once, "freeing the mutex after the cancelled launch starts the next script");
    }

    // ── the arbitration: a Cancel that records its request after the launcher's check, while the launch is still in flight ──

    [Theory]
    [InlineData("V1")]
    [InlineData("V2")]
    public async Task Cancel_RecordsItsRequestAfterTheLauncherCheckedWhileTheLaunchIsStillInFlight_CancelsThePodItself(string cancelVersion)
    {
        var service = NewService();
        service.LaunchSettleTimeoutForTests = TimeSpan.FromMilliseconds(50);
        var command = NewCommand();
        var parked = ParkPodCreate(PodOf(command));
        var starting = Task.Run(() => service.StartScript(command));
        parked.Entered.Wait(WaitLimit).ShouldBeTrue();
        using var launcherChecked = new ManualResetEventSlim();
        using var releaseLauncher = new ManualResetEventSlim();

        // The launcher has tracked the pod, found no request and is held there (still in flight) while the Cancel records its request and arbitrates.
        service.AfterHonourCheckHookForTests = () => { service.AfterHonourCheckHookForTests = null; launcherChecked.Set(); releaseLauncher.Wait(WaitLimit); };
        service.BeforeCancelRequestRecordedHookForTests = () =>
        {
            service.BeforeCancelRequestRecordedHookForTests = null;
            parked.Release.Set();
            launcherChecked.Wait(WaitLimit).ShouldBeTrue("the launcher must reach its cancel check");
        };

        Cancel(service, cancelVersion, command);
        releaseLauncher.Set();
        await starting.WaitAsync(WaitLimit);

        // V1 reports a cancel in its answer only (no terminal result is kept), so the pod's fate is what proves the cancel was not lost.
        service.IsRunningScript(command.ScriptTicket.TaskId).ShouldBeFalse("nobody else will ever consume a request recorded after the launcher's check");
        service.HasCancelRequestForTests(command.ScriptTicket.TaskId).ShouldBeFalse();
        _ops.Verify(o => o.DeletePod(PodOf(command), "test-ns", It.IsAny<int?>(), It.IsAny<string>()), Times.Once);
    }

    // ── a published terminal result is never retracted ──────────────────────

    [Fact]
    public void PendingTimeout_ARacingV1CancelOfTheQueuedScript_NeverRetractsThePublishedTimeout()
    {
        _kubernetesSettings.IsolationMutexTimeoutMinutes = 0;
        var service = NewService();
        var holder = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        var queued = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        service.StartScript(holder).State.ShouldBe(ScriptStateV2.Running);
        service.StartScript(queued).State.ShouldBe(ScriptStateV2.Pending);
        ScriptStatusResponse? seen = null;
        RacingCall? cancel = null;

        // Between publishing the timeout and leaving the queue, a V1 Cancel of the same ticket races the removal.
        service.BetweenPublishAndForgetHookForTests = () =>
        {
            service.BetweenPublishAndForgetHookForTests = null;
            cancel = RacingCall.Run(() => service.CancelScript(new CancelScriptCommand(queued.ScriptTicket, 0)));
            seen = service.GetStatus(new ScriptStatusRequest(queued.ScriptTicket, 0));
        };

        service.GetStatus(new ScriptStatusRequest(queued.ScriptTicket, 0));
        cancel!.Join();

        seen!.ExitCode.ShouldBe(ScriptExitCodes.Timeout, "a reader saw the published timeout");
        service.GetStatus(new ScriptStatusRequest(queued.ScriptTicket, 0)).ExitCode.ShouldBe(ScriptExitCodes.Timeout, "a result a reader has seen must never disappear afterwards");
        service.GetStatus(new ScriptStatusRequestV2(queued.ScriptTicket, 0)).ExitCode.ShouldBe(ScriptExitCodes.Timeout);
    }

    [Fact]
    public void CompleteV1_ThePodMonitorFailsTheTicketBetweenCompletesTwoTakes_CompleteStillGetsTheTicket_AndNothingIsLeftPublished()
    {
        var service = NewService();
        var command = NewCommand();
        service.StartScript(command).State.ShouldBe(ScriptStateV2.Running);
        SetupStuckPendingPod(command);
        var monitor = new KubernetesPodMonitor(new KubernetesPodManager(_ops.Object, _kubernetesSettings), service, _tentacleSettings, _kubernetesSettings);
        RacingCall? failing = null;

        // Complete found no terminal result; the monitor now gives up on the pod (publish Timeout, then forget the tracked entry) before Complete takes it.
        service.CompleteTakeHookForTests = () =>
        {
            service.CompleteTakeHookForTests = null;
            failing = RacingCall.Run(monitor.FailPendingPods);
            SetupPodPhase("Succeeded");
        };

        var completed = service.CompleteScript(new CompleteScriptCommand(command.ScriptTicket, 0));
        failing!.Join();

        completed.ExitCode.ShouldNotBe(ScriptExitCodes.UnknownResult, "the ticket was tracked when Complete looked: it must not be answered as unknown");
        service.GetStatus(new ScriptStatusRequest(command.ScriptTicket, 0)).ExitCode.ShouldBe(ScriptExitCodes.UnknownResult, "the completed ticket must leave no stray result behind");
    }

    // ── readers that must see a launching script ────────────────────────────

    [Theory]
    [InlineData("V1")]
    [InlineData("V2")]
    public async Task IsRunningScript_WhileThePodIsBeingCreated_IsTrue(string startVersion)
    {
        var service = NewService();
        var command = NewCommand();
        var parked = ParkPodCreate(PodOf(command));
        var starting = Task.Run(() => Start(service, startVersion, command));
        parked.Entered.Wait(WaitLimit).ShouldBeTrue();

        var running = service.IsRunningScript(command.ScriptTicket.TaskId);
        parked.Release.Set();
        await starting.WaitAsync(WaitLimit);

        running.ShouldBeTrue("a script whose pod is being created is running: the disk-pressure heal must not reclaim its workspace");
    }

    [Theory]
    [InlineData("V1")]
    [InlineData("V2")]
    public async Task StartV1_DuplicateWhileThePodIsBeingCreated_CreatesOnePod_AndReportsPending(string firstVersion)
    {
        var service = NewService();
        var command = NewCommand();
        var parked = ParkFirstPodCreate(PodOf(command));
        var starting = Task.Run(() => Start(service, firstVersion, command));
        parked.Entered.Wait(WaitLimit).ShouldBeTrue();

        var duplicate = service.StartScript(ScriptV2Mapping.ToV1(command));
        parked.Release.Set();
        await starting.WaitAsync(WaitLimit);

        duplicate.State.ShouldBe(ProcessState.Pending);
        _ops.Verify(o => o.CreatePod(It.Is<V1Pod>(p => p.Metadata.Name == PodOf(command)), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task StartV1_DuplicateWhileAQueuedScriptIsBeingLaunched_ReportsPending_AndIsNotQueuedASecondTime()
    {
        var service = NewService();
        var holder = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        var queued = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        service.StartScript(holder).State.ShouldBe(ScriptStateV2.Running);
        service.StartScript(queued).State.ShouldBe(ScriptStateV2.Pending);
        var parked = ParkFirstPodCreate(PodOf(queued));
        var releasing = Task.Run(() => service.CancelScript(new CancelScriptCommandV2(holder.ScriptTicket, 0)));
        parked.Entered.Wait(WaitLimit).ShouldBeTrue("the holder's release must dequeue the queued script");

        var duplicate = service.StartScript(ScriptV2Mapping.ToV1(queued));
        parked.Release.Set();
        await releasing.WaitAsync(WaitLimit);

        duplicate.State.ShouldBe(ProcessState.Pending);
        service.PendingScripts.ContainsKey(queued.ScriptTicket.TaskId).ShouldBeFalse("a duplicate Start of a launching script must not queue a second launch");
        _ops.Verify(o => o.CreatePod(It.Is<V1Pod>(p => p.Metadata.Name == PodOf(queued)), It.IsAny<string>()), Times.Once);
    }

    // ── a V1 reader of a launching ticket: the launch, and only it, owns the ticket's isolation mutex ──

    [Theory]
    [InlineData("V1")]
    [InlineData("V2")]
    public async Task StatusAndCompleteV1_WhileAQueuedScriptsPodIsBeingCreated_SeeItRunning_AndNeitherFreeItsMutexNorForgetIt(string releaseVersion)
    {
        var service = NewService();
        var holder = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        var launching = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        var next = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        service.StartScript(holder).State.ShouldBe(ScriptStateV2.Running);
        service.StartScript(launching).State.ShouldBe(ScriptStateV2.Pending);
        service.StartScript(next).State.ShouldBe(ScriptStateV2.Pending);
        var parked = ParkFirstPodCreate(PodOf(launching));
        var releasing = Task.Run(() => Cancel(service, releaseVersion, holder));
        parked.Entered.Wait(WaitLimit).ShouldBeTrue("the holder's release must dequeue the oldest queued script");

        var status = service.GetStatus(new ScriptStatusRequest(launching.ScriptTicket, 0));
        var completed = service.CompleteScript(new CompleteScriptCommand(launching.ScriptTicket, 0));
        var stateKeptForTheLauncher = File.Exists(Path.Combine(_workspace, launching.ScriptTicket.TaskId, "scriptstate.json"));
        var nextLaunchedBesideIt = WasCreated(next);
        parked.Release.Set();
        await releasing.WaitAsync(WaitLimit);

        status.State.ShouldBe(ProcessState.Running, "a script whose pod is being created is running: answering Complete makes the server complete it");
        completed.State.ShouldBe(ProcessState.Complete, "the V1 wire answer is unchanged: a V1 server reads any other state's exit code as the result");
        completed.ExitCode.ShouldBe(ScriptExitCodes.UnknownResult, "never a success code for a script that has not run");
        nextLaunchedBesideIt.ShouldBeFalse("only the launcher may free the isolation mutex it launches under");
        stateKeptForTheLauncher.ShouldBeTrue("the launch owns its persisted state: a Complete must not delete it mid-launch");
        service.MutexLocks.ContainsKey(launching.ScriptTicket.TaskId).ShouldBeTrue();
        service.GetStatus(new ScriptStatusRequest(launching.ScriptTicket, 0)).State.ShouldBe(ProcessState.Running, "the launched pod stays observable");
        SetupPodPhase("Succeeded");
        service.CompleteScript(new CompleteScriptCommand(launching.ScriptTicket, 0)).State.ShouldBe(ProcessState.Complete);
        WasCreated(next).ShouldBeTrue("completing the launched script frees the mutex for the next one");
    }

    [Theory]
    [InlineData("V1")]
    [InlineData("V2")]
    public async Task Complete_WhileTheLauncherIsDeletingTheCancelledPod_LeavesTheMutexToTheLauncher(string completeVersion)
    {
        var service = NewService();
        var launching = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        var next = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        var created = ParkPodCreate(PodOf(launching));
        var deleting = ParkPodDelete(PodOf(launching));
        var starting = Task.Run(() => service.StartScript(ScriptV2Mapping.ToV1(launching)));
        created.Entered.Wait(WaitLimit).ShouldBeTrue();
        service.StartScript(ScriptV2Mapping.ToV1(next)).State.ShouldBe(ProcessState.Pending);
        service.CancelScript(new CancelScriptCommand(launching.ScriptTicket, 0));
        created.Release.Set();
        deleting.Entered.Wait(WaitLimit).ShouldBeTrue("the launcher honours the Cancel by deleting its pod");

        Complete(service, completeVersion, launching);
        var nextLaunchedBesideIt = WasCreated(next);
        deleting.Release.Set();
        await starting.WaitAsync(WaitLimit);

        nextLaunchedBesideIt.ShouldBeFalse("the next script must not start beside a pod still being deleted: the launcher releases its mutex once it is gone");
        WasCreated(next).ShouldBeTrue("the launcher frees the mutex once its cancelled pod is gone");
    }

    [Fact]
    public void CancelV1_UnknownTicketBlocksTheRacingStartThenFencesDelayedDelivery()
    {
        var service = NewService();
        var command = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        var next = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        ProcessState? racingStart = null;
        service.AfterTicketClaimedHookForTests = () =>
        {
            service.AfterTicketClaimedHookForTests = null;
            racingStart = service.StartScript(ScriptV2Mapping.ToV1(command)).State;
        };

        var cancel = service.CancelScript(new CancelScriptCommand(command.ScriptTicket, 0));

        racingStart.ShouldBe(ProcessState.Pending);
        cancel.StopConfirmed.ShouldBeTrue();
        cancel.KnownTicketStopConfirmed.ShouldBeFalse();
        service.StartScript(ScriptV2Mapping.ToV1(command)).State.ShouldBe(ProcessState.Complete);
        WasCreated(command).ShouldBeFalse();
        service.StartScript(next).State.ShouldBe(ScriptStateV2.Running);
        service.MutexLocks.ContainsKey(next.ScriptTicket.TaskId).ShouldBeTrue();
    }

    [Fact]
    public void CompleteV1_OfAnUnknownTicket_ThatAStartLaunchesMeanwhile_LeavesTheNewLaunchItsMutex()
    {
        var service = NewService();
        var command = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");
        var next = NewCommand(ScriptIsolationLevel.FullIsolation, "onelaunch-mx");

        // The call found nothing to take; before it ends, the ticket's (delayed) Start launches it.
        service.AfterTicketClaimedHookForTests = () =>
        {
            service.AfterTicketClaimedHookForTests = null;
            service.StartScript(ScriptV2Mapping.ToV1(command)).State.ShouldBe(ProcessState.Running);
        };

        service.CompleteScript(new CompleteScriptCommand(command.ScriptTicket, 0));

        service.MutexLocks.ContainsKey(command.ScriptTicket.TaskId).ShouldBeTrue("a call that took nothing owns no mutex: the running script keeps its isolation");
        service.StartScript(ScriptV2Mapping.ToV1(next)).State.ShouldBe(ProcessState.Pending);
        WasCreated(next).ShouldBeFalse();
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private bool WasCreated(StartScriptCommandV2 command)
        => _ops.Invocations.Any(i => i.Method.Name == nameof(IKubernetesPodOperations.CreatePod) && ((V1Pod)i.Arguments[0]).Metadata.Name == PodOf(command));

    private static void Complete(ScriptPodService service, string version, StartScriptCommandV2 command)
    {
        if (version == "V1") service.CompleteScript(new CompleteScriptCommand(command.ScriptTicket, 0));
        else service.CompleteScript(new CompleteScriptCommandV2(command.ScriptTicket, 0));
    }

    private Park ParkPodDelete(string podName)
    {
        var park = new Park(new ManualResetEventSlim(), new ManualResetEventSlim());

        _ops.Setup(o => o.DeletePod(podName, It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>())).Callback(() =>
        {
            park.Entered.Set();
            park.Release.Wait(WaitLimit);
        });

        return park;
    }

    /// <summary>A call racing the test thread: it runs on its own thread, and Run returns once it has finished or is blocked waiting (on a lock).</summary>
    private sealed class RacingCall
    {
        private readonly Thread _thread;
        private Exception? _failure;

        private RacingCall(Action call) => _thread = new Thread(() => { try { call(); } catch (Exception ex) { _failure = ex; } }) { IsBackground = true };

        public static RacingCall Run(Action call)
        {
            var racing = new RacingCall(call);
            var waited = Stopwatch.StartNew();

            racing._thread.Start();

            while (racing._thread.IsAlive && (racing._thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) == 0 && waited.Elapsed < WaitLimit) Thread.Yield();

            return racing;
        }

        public void Join()
        {
            _thread.Join(WaitLimit).ShouldBeTrue("the racing call must finish");
            _failure.ShouldBeNull();
        }
    }

    private sealed record Park(ManualResetEventSlim Entered, ManualResetEventSlim Release);

    private void SetupPodPhase(string phase) => _ops.SetupTermination(phase);

    // The pod has sat in Pending for 10 minutes: the pod monitor gives up on it.
    private void SetupStuckPendingPod(StartScriptCommandV2 command)
    {
        var pod = new V1Pod
        {
            Metadata = new V1ObjectMeta { Name = PodOf(command), Uid = "uid-" + PodOf(command), CreationTimestamp = DateTime.UtcNow.AddMinutes(-10), Labels = new Dictionary<string, string> { ["squid.io/ticket-id"] = command.ScriptTicket.TaskId } },
            Status = new V1PodStatus { Phase = "Pending" }
        };

        _ops.Setup(o => o.ListPods(It.IsAny<string>(), It.IsAny<string>())).Returns(new V1PodList { Items = new List<V1Pod> { pod } });
        SetupPodPhase("Pending");
    }

    private ScriptPodService NewService() => new(_tentacleSettings, _kubernetesSettings, new KubernetesPodManager(_ops.Object, _kubernetesSettings));

    private static ProcessState Start(ScriptPodService service, string version, StartScriptCommandV2 command)
        => version == "V1" ? service.StartScript(ScriptV2Mapping.ToV1(command)).State : ToProcessState(service.StartScript(command).State);

    private static ProcessState ToProcessState(ScriptStateV2 state) => state switch
    {
        ScriptStateV2.Pending => ProcessState.Pending,
        ScriptStateV2.Running => ProcessState.Running,
        _ => ProcessState.Complete
    };

    private static void Cancel(ScriptPodService service, string version, StartScriptCommandV2 command)
    {
        if (version == "V1") service.CancelScript(new CancelScriptCommand(command.ScriptTicket, 0));
        else service.CancelScript(new CancelScriptCommandV2(command.ScriptTicket, 0));
    }

    private static string PodOf(StartScriptCommandV2 command) => $"squid-script-{command.ScriptTicket.TaskId[..12]}";

    private static StartScriptCommandV2 NewCommand(ScriptIsolationLevel isolation = ScriptIsolationLevel.NoIsolation, string? mutexName = null, bool requireProcessTreeStop = false)
        => new() { ScriptTicket = new ScriptTicket(Guid.NewGuid().ToString("N")), ScriptBody = "echo hi", Isolation = isolation, IsolationMutexName = mutexName, RequireProcessTreeStop = requireProcessTreeStop, ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(5) };

    private Park ParkPodCreate(string podName)
    {
        var park = new Park(new ManualResetEventSlim(), new ManualResetEventSlim());

        _ops.Setup(o => o.CreatePod(It.Is<V1Pod>(p => p.Metadata.Name == podName), It.IsAny<string>())).Returns((V1Pod pod, string ns) =>
        {
            park.Entered.Set();
            park.Release.Wait(WaitLimit);

            return pod;
        });

        return park;
    }

    // Only the first creation of this pod parks; a second one (a duplicate launch) returns at once so the test fails fast instead of hanging.
    private Park ParkFirstPodCreate(string podName)
    {
        var park = new Park(new ManualResetEventSlim(), new ManualResetEventSlim());
        var calls = 0;

        _ops.Setup(o => o.CreatePod(It.Is<V1Pod>(p => p.Metadata.Name == podName), It.IsAny<string>())).Returns((V1Pod pod, string ns) =>
        {
            if (Interlocked.Increment(ref calls) > 1) return pod;

            park.Entered.Set();
            park.Release.Wait(WaitLimit);

            return pod;
        });

        return park;
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_workspace)) Directory.Delete(_workspace, recursive: true); } catch { }
    }
}
