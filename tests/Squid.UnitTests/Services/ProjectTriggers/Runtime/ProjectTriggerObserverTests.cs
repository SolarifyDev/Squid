using Autofac;
using Microsoft.Extensions.Time.Testing;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Services.ProjectTriggers;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.UnitTests.Services.ProjectTriggers.Runtime;

public class ProjectTriggerObserverTests
{
    private const string Key = "source";
    private readonly FakeTimeProvider _clock = new();
    private readonly Mock<IProjectTriggerHandler> _handler = new();
    private readonly Mock<IProjectTriggerPollingSource> _source = new();
    private TriggerEvaluation _committed;

    [Theory]
    [InlineData(ProjectTriggerTypes.GitRepository, 110)]
    [InlineData(ProjectTriggerTypes.Scheduled, 20)]
    public async Task TimeoutPreservesCursorAndSchedulesRetryAfterTheFailedCheck(string type, int seconds)
    {
        _source.Setup(s => s.PollAsync(It.IsAny<ProjectTriggerDefinition>(), "last", It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Returns<ProjectTriggerDefinition, string, DateTimeOffset, CancellationToken>((_, _, _, ct) =>
            {
                _clock.Advance(TimeSpan.FromSeconds(seconds - 1));
                ct.ThrowIfCancellationRequested();
                _clock.Advance(TimeSpan.FromSeconds(1));
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The poll did not time out.");
            });

        await PollAsync(type);

        _committed.Summary.ShouldBe("Source check timed out.");
        _committed.NextCursor.ShouldBe("last");
        _committed.Occurrences.ShouldBeEmpty();
        _committed.NextDueAt.ShouldBe(_clock.GetUtcNow().AddMinutes(1));
    }

    [Fact]
    public async Task CallerCancellationDoesNotRecordAFailedPoll()
    {
        using var stop = new CancellationTokenSource();
        _source.Setup(s => s.PollAsync(It.IsAny<ProjectTriggerDefinition>(), "last", It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback(() => stop.Cancel()).ThrowsAsync(new OperationCanceledException());

        await Should.ThrowAsync<OperationCanceledException>(() => PollAsync(ProjectTriggerTypes.GitRepository, stop.Token));

        _committed.ShouldBeNull();
    }

    [Theory]
    [InlineData("rejected", "No version satisfies the Channel rules.")]
    [InlineData("git", "Reading the repository took too long.")]
    [InlineData("unexpected", "Source check failed.")]
    public async Task EvaluationOnlyExposesSafeReasons(string failure, string expected)
    {
        Exception error = failure switch
        {
            "rejected" => new TriggerActionRejectedException(expected),
            "git" => new GitSourceException(GitSourceErrorKind.TimedOut),
            _ => new InvalidOperationException("private provider details")
        };
        _source.Setup(s => s.PollAsync(It.IsAny<ProjectTriggerDefinition>(), "last", It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TriggerObservation(Key, "{}", _clock.GetUtcNow()));
        _handler.Setup(h => h.EvaluateAsync(It.IsAny<ProjectTriggerDefinition>(), It.IsAny<TriggerObservation>(), "last", It.IsAny<CancellationToken>()))
            .ThrowsAsync(error);

        await PollAsync(ProjectTriggerTypes.GitRepository);

        _committed.Summary.ShouldBe(expected);
        _committed.NextCursor.ShouldBe("last");
        _committed.Occurrences.ShouldBeEmpty();
    }

    [Fact]
    public async Task SlowGitReadDoesNotDelayAScheduledCheckInTheSameBatch()
    {
        var git = new TaskCompletionSource<TriggerObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var data = new Mock<IProjectTriggerRunDataProvider>();
        var registry = new Mock<IProjectTriggerRegistry>();
        var builder = new ContainerBuilder();
        builder.RegisterInstance(data.Object);
        builder.RegisterInstance(registry.Object);
        builder.RegisterInstance(Mock.Of<IProjectTriggerAccess>());
        builder.RegisterType<ProjectTriggerObserver>();
        builder.RegisterInstance<TimeProvider>(_clock);
        var now = _clock.GetUtcNow();
        foreach (var (type, id) in new[] { (ProjectTriggerTypes.GitRepository, 1), (ProjectTriggerTypes.Scheduled, 2) })
        {
            var trigger = new ProjectTrigger { Id = id, TriggerType = type };
            var source = new Mock<IProjectTriggerPollingSource>();
            source.SetupGet(s => s.TriggerType).Returns(type);
            source.SetupGet(s => s.SourceKey).Returns(Key);
            source.Setup(s => s.PollAsync(It.IsAny<ProjectTriggerDefinition>(), null, now, It.IsAny<CancellationToken>()))
                .Returns(() => id == 1 ? git.Task : Task.FromResult(new TriggerObservation(Key, "{}", now)));
            data.Setup(d => d.FindDueSourcesAsync(type, Key, now, 2, default)).ReturnsAsync(new List<ProjectTriggerDueSource> { new(id, now) });
            var snapshot = new ProjectTriggerSourceSnapshot(trigger, new ProjectTriggerState { NextDueAt = now });
            data.Setup(d => d.TryClaimPollAsync(snapshot, Key, _clock, It.IsAny<TimeSpan>(), default)).ReturnsAsync(snapshot.State);
            data.Setup(d => d.ReadSnapshotAsync(id, Key, default)).ReturnsAsync(snapshot);
            data.Setup(d => d.CommitObservationAsync(snapshot, Key, It.IsAny<TriggerObservation>(), It.IsAny<TriggerEvaluation>(), _clock, default))
                .Callback(() => { if (id == 2) scheduled.TrySetResult(); })
                .ReturnsAsync(new ProjectTriggerObservationCommit(false, 0));
            registry.Setup(r => r.Resolve(type, trigger.ActionType)).Returns(_handler.Object);
            builder.RegisterInstance(source.Object);
        }
        _handler.Setup(h => h.EvaluateAsync(It.IsAny<ProjectTriggerDefinition>(), It.IsAny<TriggerObservation>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TriggerEvaluation("ok", [], "Checked."));
        await using var scope = builder.Build();
        var scan = new ProjectTriggerDueScanner(scope, _clock).ScanDueAsync(2);
        try
        {
            await scheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            scan.IsCompleted.ShouldBeFalse();
        }
        finally { git.TrySetResult(new TriggerObservation(Key, "{}", now)); }
        (await scan).ShouldBe(2);
    }

    private async Task PollAsync(string type, CancellationToken ct = default)
    {
        var trigger = new ProjectTrigger { Id = 1, TriggerType = type, ActionType = ProjectTriggerActions.CreateRelease };
        var snapshot = new ProjectTriggerSourceSnapshot(trigger, new ProjectTriggerState { Cursor = "last", NextDueAt = _clock.GetUtcNow() });
        var data = new Mock<IProjectTriggerRunDataProvider>();
        data.Setup(d => d.ReadSnapshotAsync(1, Key, ct)).ReturnsAsync(snapshot);
        data.Setup(d => d.TryClaimPollAsync(snapshot, Key, _clock, TimeSpan.FromSeconds(140), ct)).ReturnsAsync(snapshot.State);
        data.Setup(d => d.CommitObservationAsync(snapshot, Key, It.IsAny<TriggerObservation>(), It.IsAny<TriggerEvaluation>(), _clock, ct))
            .Callback<ProjectTriggerSourceSnapshot, string, TriggerObservation, TriggerEvaluation, TimeProvider, CancellationToken>(
                (_, _, _, result, _, _) => _committed = result)
            .ReturnsAsync(new ProjectTriggerObservationCommit(false, 0));

        var registry = new Mock<IProjectTriggerRegistry>();
        registry.Setup(r => r.Resolve(type, trigger.ActionType)).Returns(_handler.Object);
        _source.SetupGet(s => s.TriggerType).Returns(type);
        _source.SetupGet(s => s.SourceKey).Returns(Key);

        var builder = new ContainerBuilder();
        builder.RegisterInstance(data.Object);
        builder.RegisterInstance(registry.Object);
        builder.RegisterInstance(_source.Object);
        builder.RegisterInstance(Mock.Of<IProjectTriggerAccess>());
        if (type == ProjectTriggerTypes.GitRepository)
            _source.SetupGet(s => s.AdditionalReadBudget).Returns(TimeSpan.FromSeconds(90));
        await using var scope = builder.Build();

        await new ProjectTriggerObserver(scope, _clock).PollAsync(1, type, Key, ct);
    }
}
