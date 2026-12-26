using System.Linq;
using Autofac;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Identity;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.OctopusImport;
using Squid.Core.Services.OctopusImport.Exceptions;
using Squid.Core.Settings.LiveEvents;
using Squid.Core.Settings.OctopusImport;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.Events;
using Squid.Message.Models.OctopusImport;
using Squid.Message.Requests.OctopusImport;
using Squid.UnitTests.Services.Deployments.ServerTask;
using Squid.UnitTests.Services.LiveEvents;

namespace Squid.UnitTests.Services.OctopusImport;

/// <summary>When the wait for an import ends, what it tells meanwhile, and that calls share a read only with their own owner's calls.</summary>
public class OctopusImportWaiterTests
{
    private const int Owner = 5;
    private const int SpaceId = 3;

    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(20);
    private static readonly Guid SessionId = Guid.NewGuid();
    private static readonly Guid Before = Guid.NewGuid();
    private static readonly Guid Later = Guid.NewGuid();

    private readonly FakeLiveRelay.Channel _servers = new();
    private readonly LiveSignal _live;
    private readonly CountingWatcher _watcher;
    private readonly CallProgress _progress = new();
    private readonly OctopusImportPulses _pulses;
    private readonly List<string> _told = [];

    private volatile OctopusImportSessionDto _session = new() { SessionId = SessionId, State = OctopusImportSessionState.Validated };
    private int _reads;

    public OctopusImportWaiterTests()
    {
        _live = new LiveSignal(new FakeLiveRelay(_servers));
        _watcher = new CountingWatcher(_live);

        var builder = new ContainerBuilder();
        builder.RegisterInstance<ICurrentUser>(new InternalUser());
        builder.Register(c => SessionsOf(c.Resolve<ICurrentUser>())).InstancePerLifetimeScope();
        _pulses = new OctopusImportPulses(builder.Build(), new OctopusImportWaitSetting { ReadGapMilliseconds = 100 });
    }

    // The failure of the attempt before (B) stays on the session until the next attempt begins; another one (L) ended the attempt that is waited for.
    [Theory]
    [InlineData(OctopusImportSessionState.Uploaded, null, null, OctopusImportRunState.NotStarted)]
    [InlineData(OctopusImportSessionState.Validated, null, null, OctopusImportRunState.NotStarted)]
    [InlineData(OctopusImportSessionState.Validated, "B", null, OctopusImportRunState.Finished)]
    [InlineData(OctopusImportSessionState.Validated, "B", "B", OctopusImportRunState.NotStarted)]
    [InlineData(OctopusImportSessionState.Validated, "L", "B", OctopusImportRunState.Finished)]
    [InlineData(OctopusImportSessionState.Importing, null, "B", OctopusImportRunState.Running)]
    [InlineData(OctopusImportSessionState.Succeeded, null, "B", OctopusImportRunState.Finished)]
    [InlineData(OctopusImportSessionState.Failed, null, null, OctopusImportRunState.Finished)]
    [InlineData(OctopusImportSessionState.Expired, null, null, OctopusImportRunState.Finished)]
    public void TheAttemptBefore_IsNeverTakenForThisOne(OctopusImportSessionState state, string failure, string after, OctopusImportRunState expected)
    {
        var session = new OctopusImportSessionDto { State = state, LastConfirmationFailure = failure == null ? null : new OctopusImportConfirmationFailureDto { AttemptId = failure == "B" ? Before : Later } };

        OctopusImportWaiter.StateOf(session, after == null ? null : Before).ShouldBe(expected);
    }

    [Fact]
    public async Task WhoHearsProgress_IsToldEachStage_Cleaned_AndAnotherServerEndsTheWait()
    {
        _progress.Listen((message, _) =>
        {
            lock (_told) _told.Add(message);

            return Task.CompletedTask;
        });
        var elsewhere = new LiveSignal(new FakeLiveRelay(_servers));
        var wait = WaitAsync();
        await _watcher.SleptAsync(1);

        await ShowAsync(2, Importing(OctopusImportConfirmationStage.WaitingForSpaceLock));
        await ShowAsync(3, Importing(OctopusImportConfirmationStage.Importing, new OctopusImportConfirmationItemDto { Kind = "Release", Name = "1.0\u202e\u001b[31m", ProjectName = "Shop" }));
        await ShowAsync(4, Importing(OctopusImportConfirmationStage.Committing));
        _session = Ended(OctopusImportSessionState.Succeeded);
        elsewhere.Changed(LiveTopic.OctopusImport(SessionId));
        var answer = await wait.WaitAsync(Soon);

        _told.Count.ShouldBe(4);
        _told[0].ShouldBe("The Octopus import has not started yet");
        _told[1].ShouldBe("Importing from Octopus: waiting for another import into this space");
        _told[2].ShouldStartWith("Importing from Octopus: 3 of 9 items — Release 1.0");
        _told[2].ShouldEndWith("(Shop)");
        _told[2].ShouldNotContain('\u202e');
        _told[2].ShouldNotContain('\u001b');
        _told[3].ShouldBe("Importing from Octopus: saving");
        answer.Outcomes.ShouldBe(new Dictionary<OctopusImportResourceOutcomeState, int> { [OctopusImportResourceOutcomeState.Created] = 2 });
        answer.MissingSecrets.ShouldBe(1);
    }

    [Fact]
    public async Task AFailure_SaysWhy_AndNotWhatAnAttemptBeforeDid()
    {
        _session = Ended(OctopusImportSessionState.Validated);
        _session.LastConfirmationFailure = new OctopusImportConfirmationFailureDto { AttemptId = Later, Diagnostics = [new OctopusImportDiagnosticDto { Severity = OctopusImportCompatibilitySeverity.Blocker, Code = OctopusImportPreviewDiagnosticCodes.MissingTargetRole, Message = "no target", ResourceType = "Project", ResourceName = "Sho\u001bp" }] };

        var answer = await WaitAsync();

        answer.State.ShouldBe(OctopusImportRunState.Finished);
        answer.FailedAttemptId.ShouldBe(Later);
        var problem = answer.Problems.ShouldHaveSingleItem().Message;
        problem.ShouldContain("Sho");
        problem.ShouldNotContain('\u001b');
        answer.Outcomes.ShouldBeEmpty();
        answer.MissingSecrets.ShouldBe(0);
    }

    [Fact]
    public async Task TheTimeIsUp_AnswersHowFarItIs()
    {
        _session = Importing(OctopusImportConfirmationStage.Importing);

        var answer = await WaitAsync(seconds: 1).WaitAsync(Soon);

        (answer.State, answer.ItemsDone, answer.ItemsTotal).ShouldBe((OctopusImportRunState.Running, 3, 9));
    }

    [Fact]
    public async Task ManyCallsOfTheOwner_ShareAReadOrTwo_AndSomebodyElseIsRefused()
    {
        const int callers = 50;
        _session = Importing(OctopusImportConfirmationStage.Importing);
        var waits = Enumerable.Range(0, callers).Select(_ => WaitAsync()).ToList();
        await _watcher.SleptAsync(callers);
        _reads.ShouldBeLessThan(callers / 2);

        await Should.ThrowAsync<OctopusImportSessionNotFoundException>(() => WaitAsync(user: Owner + 1).WaitAsync(Soon));

        _session = Ended(OctopusImportSessionState.Failed);
        _live.Changed(LiveTopic.OctopusImport(SessionId));
        (await Task.WhenAll(waits).WaitAsync(Soon)).ShouldAllBe(import => import.State == OctopusImportRunState.Finished);
    }

    // Nobody confirmed the import: also the assistant's call in the server ends after what was asked. One that runs is waited for to its end.
    [Theory]
    [InlineData(OctopusImportSessionState.Validated, false)]
    [InlineData(OctopusImportSessionState.Importing, true)]
    public async Task InTheServer_OnlyAnImportThatRuns_IsWaitedForLongerThanAsked(OctopusImportSessionState state, bool waitsOn)
    {
        _session = new OctopusImportSessionDto { SessionId = SessionId, State = state };

        var wait = WaitAsync(seconds: 1, origin: CallerOrigin.Assistant);

        (await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(4))) == wait).ShouldBe(!waitsOn);
        _session = Ended(OctopusImportSessionState.Succeeded);
        _live.Changed(LiveTopic.OctopusImport(SessionId));
        (await wait.WaitAsync(Soon)).State.ShouldBe(waitsOn ? OctopusImportRunState.Finished : OctopusImportRunState.NotStarted);
    }

    [Theory]
    [InlineData(null, SpaceId)]
    [InlineData(Owner, null)]
    public async Task WithoutAUserOrASpace_NothingIsRead(int? user, int? space)
    {
        await Should.ThrowAsync<UnauthorizedAccessException>(() => WaitAsync(user: user, space: space));

        _reads.ShouldBe(0);
    }

    private async Task ShowAsync(int sleeps, OctopusImportSessionDto session)
    {
        _session = session;
        _live.Changed(LiveTopic.OctopusImport(SessionId));
        await _watcher.SleptAsync(sleeps);
    }

    private static OctopusImportSessionDto Importing(OctopusImportConfirmationStage stage, OctopusImportConfirmationItemDto current = null) => new() { SessionId = SessionId, State = OctopusImportSessionState.Importing, ConfirmationProgress = new OctopusImportConfirmationProgressDto { Stage = stage, ItemsDone = 3, ItemsTotal = 9, Current = current } };

    private static OctopusImportSessionDto Ended(OctopusImportSessionState state) => new() { SessionId = SessionId, State = state, Result = new OctopusImportSessionResultDto { Resources = [Created(), Created()], MissingSensitiveValues = [new OctopusImportMissingSensitiveValueDto()] } };

    private static OctopusImportResourceResultDto Created() => new() { OutcomeState = OctopusImportResourceOutcomeState.Created };

    private IOctopusImportSessionService SessionsOf(ICurrentUser user)
    {
        var sessions = new Mock<IOctopusImportSessionService>();
        sessions.Setup(s => s.GetSessionAsync(SessionId, SpaceId, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            Interlocked.Increment(ref _reads);

            return user.Id == Owner ? _session : throw new OctopusImportSessionNotFoundException(SessionId);
        });

        return sessions.Object;
    }

    private Task<OctopusImportRunDto> WaitAsync(int seconds = 25, int? user = Owner, int? space = SpaceId, CallerOrigin origin = CallerOrigin.None)
    {
        var provenance = new Mock<IRequestProvenanceAccessor>();
        provenance.Setup(p => p.Current).Returns(RequestProvenance.Server with { Origin = origin });
        var currentUser = new Mock<ICurrentUser>();
        currentUser.Setup(u => u.Id).Returns(user);
        var calls = new CallWaiter(_watcher, new LiveEventSetting { FallbackReadMilliseconds = 60_000 }, _progress, provenance.Object, new Mock<IAssistantRunAccessor>().Object);

        return new OctopusImportWaiter(_pulses, calls, currentUser.Object, new OctopusImportWaitSetting()).WaitAsync(new WaitOctopusImportRequest { SpaceId = space, SessionId = SessionId, WaitSeconds = seconds }, CancellationToken.None);
    }
}
