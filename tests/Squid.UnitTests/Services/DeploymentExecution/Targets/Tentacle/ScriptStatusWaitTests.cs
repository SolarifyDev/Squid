using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Halibut;
using Moq;
using Squid.Core.Halibut;
using Squid.Core.Halibut.Resilience;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Tentacle.Dispatchers;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Settings.Halibut;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Message.Models.Deployments.Execution;
using Squid.UnitTests.Halibut;
using Environment = System.Environment;

namespace Squid.UnitTests.Services.DeploymentExecution.Targets.Tentacle;

/// <summary>The server side of a held status call: who is asked to wait, how soon it is asked again, and what a stop or a lost agent does to a call that is still held.</summary>
[Collection("HalibutPollingWorkAdmissionStaticState")]
public class ScriptStatusWaitTests
{
    private const int MachineId = 4242;

    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(6);

    private readonly InMemoryMachineRuntimeCapabilitiesCache _cache = new();
    internal readonly WaitingAgent _agent = new();
    private readonly Mock<IHalibutClientFactory> _v1 = new();
    private readonly Mock<IScriptServiceV2ClientFactory> _v2 = new();

    public ScriptStatusWaitTests()
    {
        _v2.Setup(f => f.CreateScriptServiceV2Client(It.IsAny<ServiceEndPoint>())).Returns(_agent);
    }

    [Theory]
    [InlineData(true, 15_000)]
    [InlineData(false, 0)]
    public async Task OnlyAnAgentThatAdvertisesIt_IsAskedToWait(bool advertised, int expected)
    {
        Advertise(advertised);
        _agent.Answers.Enqueue(Task.FromResult(Finished));

        await Strategy(new ObserverSettings()).ExecuteScriptAsync(Request(), CancellationToken.None).WaitAsync(Soon);

        _agent.Asked.ShouldHaveSingleItem().WaitMilliseconds.ShouldBe(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAnswerThatWaited_IsAskedAgainAfterTheGap_AnyOtherAfterTheBackOff(bool waited)
    {
        Advertise(true);
        var observing = waited ? new ObserverSettings { StatusWaitGapMs = 1, InitialPollIntervalMs = 60_000 } : new ObserverSettings { StatusWaitGapMs = 60_000, InitialPollIntervalMs = 1 };

        for (var i = 0; i < 5; i++) _agent.Answers.Enqueue(Task.FromResult(waited ? Running.AfterWaiting() : Running));

        _agent.Answers.Enqueue(Task.FromResult(Finished));

        var result = await Strategy(observing).ExecuteScriptAsync(Request(), CancellationToken.None).WaitAsync(Soon);

        result.Success.ShouldBeTrue();
        _agent.Asked.Count.ShouldBe(6);
    }

    // An agent that never waits is asked less and less often, as before: 50, 100, 200, 400 and 800 ms, not 50 ms each time.
    [Fact]
    public async Task AnAgentThatDoesNotWait_IsAskedLessAndLessOften()
    {
        Advertise(false);

        for (var i = 0; i < 5; i++) _agent.Answers.Enqueue(Task.FromResult(Running));

        _agent.Answers.Enqueue(Task.FromResult(Finished));

        var clock = Stopwatch.StartNew();
        await Strategy(new ObserverSettings { InitialPollIntervalMs = 50, PollBackoffFactor = 2 }).ExecuteScriptAsync(Request(), CancellationToken.None).WaitAsync(Soon);

        clock.Elapsed.ShouldBeGreaterThan(TimeSpan.FromMilliseconds(1500));
    }

    // A silent script: the agent holds each call as long as it is asked to, so asking for the full wait would stop the script up to 15 s late.
    [Fact]
    public async Task ASilentScript_IsStoppedAtItsTimeLimit_NotWhenAHeldCallEnds()
    {
        Advertise(true);
        _agent.HoldsAsAsked = true;
        var request = Request();
        request.Timeout = TimeSpan.FromSeconds(1);

        var result = await Strategy(new ObserverSettings()).ExecuteScriptAsync(request, CancellationToken.None).WaitAsync(Soon);

        result.ExitCode.ShouldBe(ScriptExitCodes.Timeout);
        _agent.Asked.ShouldAllBe(r => r.WaitMilliseconds >= 1 && r.WaitMilliseconds <= 1000);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task AStop_LeavesAHeldCallAtOnce_AndCancelsTheScriptUnlessItIsAPause(bool isFinal, int cancels)
    {
        Advertise(true);
        _agent.Answers.Enqueue(new TaskCompletionSource<ScriptStatusResponseV2>().Task);
        using var stop = new CancellationTokenSource();
        var request = Request();
        request.ShouldCancelRemoteScript = () => isFinal;

        var running = Strategy(new ObserverSettings()).ExecuteScriptAsync(request, stop.Token);
        await _agent.FirstAsked.Task.WaitAsync(Soon);
        stop.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => running.WaitAsync(Soon));
        _agent.Cancels.ShouldBe(cancels);
    }

    [Fact]
    public async Task AnAgentFoundGone_EndsAHeldCall_AndItsScriptIsLeftRunning()
    {
        Advertise(true);
        _agent.Answers.Enqueue(new TaskCompletionSource<ScriptStatusResponseV2>().Task);
        var probe = new Mock<IAgentLivenessProbe>();
        probe.Setup(p => p.ProbeAsync(It.IsAny<ServiceEndPoint>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var request = Request();
        request.ShouldCancelRemoteScript = () => true;

        var running = Strategy(new ObserverSettings(), probe.Object).ExecuteScriptAsync(request, CancellationToken.None);

        await Should.ThrowAsync<AgentUnreachableException>(() => running.WaitAsync(Soon));
        _agent.Cancels.ShouldBe(0, "the task pauses, and a resume finds the script again");
    }

    [Fact]
    public async Task ACallLeftBehind_ThatFailsLater_HasItsFailureObserved()
    {
        var unobserved = new ConcurrentBag<Exception>();
        var failure = new InvalidOperationException($"left behind {Guid.NewGuid():N}");
        void Record(object sender, UnobservedTaskExceptionEventArgs e) => unobserved.Add(e.Exception.GetBaseException());
        TaskScheduler.UnobservedTaskException += Record;

        try
        {
            await LeaveACallThatFailsLaterAsync(failure);
            GC.Collect();
            GC.WaitForPendingFinalizers();

            unobserved.ShouldNotContain(failure);
        }
        finally { TaskScheduler.UnobservedTaskException -= Record; }
    }

    private static async Task LeaveACallThatFailsLaterAsync(Exception failure)
    {
        var agent = new WaitingAgent();
        var held = new TaskCompletionSource<ScriptStatusResponseV2>();
        agent.Answers.Enqueue(held.Task);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Should.ThrowAsync<OperationCanceledException>(() => new V2ScriptAgentClient(agent, TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1), stop.Token).GetStatusAsync(new ScriptTicket("t"), 0).WaitAsync(Soon));

        held.SetException(failure);
    }

    private static readonly ScriptStatusResponseV2 Running = new(new ScriptTicket("t"), ScriptStateV2.Running, 0, new List<ProcessOutput>(), 0);
    private static readonly ScriptStatusResponseV2 Finished = new(new ScriptTicket("t"), ScriptStateV2.Completed, 0, new List<ProcessOutput>(), 0);

    internal void Advertise(bool statusWait)
        => _cache.Store(MachineId, new Dictionary<string, string> { ["os"] = "Linux" }, "2.0.0", statusWait ? new[] { ScriptServiceCapabilities.V2, ScriptServiceCapabilities.StatusWait } : new[] { ScriptServiceCapabilities.V2 });

    internal HalibutMachineExecutionStrategy Strategy(ObserverSettings observing, IAgentLivenessProbe probe = null)
    {
        var observer = new HalibutScriptObserver(observing, new LivenessSettings { ProbeIntervalSeconds = 1, FailureThreshold = 1 }, probe);
        var selector = new ScriptDispatcherSelector(new IScriptDispatcher[] { new V1ScriptDispatcher(_v1.Object), new V2ScriptDispatcher(_v2.Object) }, _cache);

        return new HalibutMachineExecutionStrategy(_v1.Object, new CalamariPayloadBuilder(new Mock<IYamlNuGetPacker>().Object), observer, new HalibutSetting(), capabilitiesCache: _cache, dispatcherSelector: selector);
    }

    internal static ScriptExecutionRequest Request() => new()
    {
        Machine = new Machine { Id = MachineId, Name = "waiting", Endpoint = """{"CommunicationStyle":"KubernetesAgent","SubscriptionId":"sub-wait","Thumbprint":"AABBCCDD"}""" },
        ScriptBody = "echo hi",
        ExecutionMode = ExecutionMode.DirectScript,
        Syntax = ScriptSyntax.Bash,
        ReleaseVersion = "1.0.0",
        ServerTaskId = 1,
        StepName = "step",
        ActionName = "action",
        Variables = new List<Squid.Message.Models.Deployments.Variable.VariableDto>()
    };

    internal sealed class WaitingAgent : IAsyncScriptServiceV2
    {
        private int _cancels;

        public ConcurrentQueue<Task<ScriptStatusResponseV2>> Answers { get; } = new();
        public ConcurrentQueue<ScriptStatusRequestV2> Asked { get; } = new();
        public TaskCompletionSource FirstAsked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Cancels => _cancels;
        public bool HoldsAsAsked { get; set; }

        public Task<ScriptStatusResponseV2> StartScriptAsync(StartScriptCommandV2 command) => Task.FromResult(Running);

        public Task<ScriptStatusResponseV2> GetStatusAsync(ScriptStatusRequestV2 request)
        {
            Asked.Enqueue(request);
            FirstAsked.TrySetResult();

            if (HoldsAsAsked) return HoldAsync(request.WaitMilliseconds);

            return Answers.TryDequeue(out var answer) ? answer : Task.FromResult(Finished);
        }

        private static async Task<ScriptStatusResponseV2> HoldAsync(int milliseconds)
        {
            await Task.Delay(milliseconds);

            return Running.AfterWaiting();
        }

        public Task<ScriptStatusResponseV2> CancelScriptAsync(CancelScriptCommandV2 command)
        {
            Interlocked.Increment(ref _cancels);

            return Task.FromResult(Finished);
        }

        public Task<CompleteScriptResponseV2> CompleteScriptAsync(CompleteScriptCommandV2 command) => Task.FromResult(new CompleteScriptResponseV2(command.Ticket, CompleteScriptOutcomeV2.Completed, Finished));
    }
}

/// <summary>Apart from the others because the receive limit is an environment variable of the whole process.</summary>
[Collection(HalibutEnvVarCollection.Name)]
public class ScriptStatusWaitReceiveLimitTests
{
    // Halibut gives up on an answer after its receive limit: a call held for longer looks like a lost agent, and the deployment pauses.
    [Theory]
    [InlineData("10", 5_000)]
    [InlineData("30", 15_000)]
    [InlineData("120", 15_000)]
    public async Task AWait_EndsWellBeforeTheReceiveLimitOfTheInstallation(string seconds, int expected)
    {
        var server = new ScriptStatusWaitTests();
        server.Advertise(true);
        Environment.SetEnvironmentVariable(HalibutModule.TcpReceiveResponseTimeoutSecondsEnvVar, seconds);

        try
        {
            await server.Strategy(new ObserverSettings()).ExecuteScriptAsync(ScriptStatusWaitTests.Request(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            Environment.SetEnvironmentVariable(HalibutModule.TcpReceiveResponseTimeoutSecondsEnvVar, null);
        }

        server._agent.Asked.ShouldHaveSingleItem().WaitMilliseconds.ShouldBe(expected);
    }
}
