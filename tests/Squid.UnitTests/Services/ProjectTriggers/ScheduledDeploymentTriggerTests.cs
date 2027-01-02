using System.Globalization;
using System.Linq;
using System.Net.Http;
using Squid.Core.Services.ProjectTriggers;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.Scheduled;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.UnitTests.Services.ProjectTriggers;

public class ScheduledDeploymentTriggerTests
{
    private readonly Mock<ITriggerActionDataProvider> _data = new();
    private readonly Mock<ITriggerDeploymentHistory> _history = new();
    private readonly Mock<ITriggerReleasePackageResolver> _packages = new();

    [Theory]
    [InlineData("""{"type":"Daily","daysOfWeek":["Monday","Friday"],"interval":"Once","startTime":"09:30"}""",
        "2026-12-04T09:30:00Z", "2026-12-07T09:30:00Z")]
    [InlineData("""{"type":"Daily","daysOfWeek":["Monday"],"interval":"Minutes","every":17,"runAfter":"08:55","runUntil":"09:29"}""",
        "2026-12-07T09:12:00Z", "2026-12-07T09:29:00Z")]
    [InlineData("""{"type":"Daily","daysOfWeek":["Monday"],"interval":"Hours","every":2,"runAfter":"08:25","runUntil":"12:24"}""",
        "2026-12-07T10:25:00Z", "2026-12-14T08:25:00Z")]
    [InlineData("""{"type":"DaysPerMonth","on":"SpecificDate","date":"Last","startTime":"00:00"}""",
        "2024-02-01T00:00:00Z", "2024-02-29T00:00:00Z")]
    [InlineData("""{"type":"DaysPerMonth","on":"SpecificDate","date":"31","startTime":"00:00"}""",
        "2024-04-01T00:00:00Z", "2024-05-31T00:00:00Z")]
    [InlineData("""{"type":"DaysPerMonth","on":"SpecificDayOfWeek","dayOfWeekOrdinal":"Fourth","dayOfWeek":"Monday","startTime":"12:00"}""",
        "2024-04-01T00:00:00Z", "2024-04-22T12:00:00Z")]
    [InlineData("""{"type":"DaysPerMonth","on":"SpecificDayOfWeek","dayOfWeekOrdinal":"Last","dayOfWeek":"Monday","startTime":"12:00"}""",
        "2024-04-01T00:00:00Z", "2024-04-29T12:00:00Z")]
    [InlineData("""{"expression":"15 0 6 * * Mon-Fri 2028-2032/2,2035","type":"CronExpression"}""",
        "2028-12-31T12:00:00Z", "2030-01-01T06:00:15Z")]
    [InlineData("""{"type":"CronExpression","expression":"0 0 0 29 2 * 9600"}""",
        "2026-01-01T00:00:00Z", "9600-02-29T00:00:00Z")]
    public void NextDueUsesTheSelectedCalendar(string schedule, string after, string expected)
    {
        var clock = Clock(schedule);
        clock.Next(Instant(after)).ShouldBe(Instant(expected));
    }

    [Fact]
    public void LastYearCanEndWithoutARepresentableUtcOccurrence()
    {
        var clock = Clock("""{"type":"CronExpression","expression":"0 0 23 31 12 * 9999"}""", "America/New_York");
        clock.Next(Instant("2026-01-01T00:00:00Z")).ShouldBeNull();
    }

    [Theory]
    [InlineData("0 30 2 * * *", "2026-03-08T05:00:00Z", "2026-03-09T06:30:00Z")]
    [InlineData("0 30 1 * * *", "2026-11-01T04:00:00Z", "2026-11-01T05:30:00Z")]
    [InlineData("0 30 1 * * *", "2026-11-01T05:30:00Z", "2026-11-02T06:30:00Z")]
    public void SpringGapIsSkippedAndAutumnOverlapRunsOnce(string expression, string after, string expected)
    {
        var clock = Clock($$"""{"type":"CronExpression","expression":"{{expression}}"}""", "America/New_York");
        clock.Next(Instant(after)).ShouldBe(Instant(expected));
    }

    [Theory]
    [InlineData("""{"type":"CronExpression","expression":"* * * * *"}""")]
    [InlineData("""{"type":"CronExpression","expression":"0 0 2 * * * 2026/0"}""")]
    [InlineData("""{"type":"Daily","daysOfWeek":[],"interval":"Once","startTime":"12:30"}""")]
    [InlineData("""{"type":"Daily","daysOfWeek":["Monday"],"interval":"Hours","runAfter":"12:30","runUntil":"11:30"}""")]
    [InlineData("""{"type":"DaysPerMonth","on":"SpecificDate","date":"32","startTime":"12:30"}""")]
    public void InvalidSchedulesAreRejected(string schedule) => Should.Throw<ArgumentException>(() => Clock(schedule));

    [Theory]
    [InlineData(false, 10, true)]
    [InlineData(true, 10, false)]
    [InlineData(false, 11, false)]
    public async Task PromotionComparesReleaseIdentityAcrossDestinationChannels(bool redeploy, int destinationRelease, bool skipped)
    {
        var source = new SuccessfulTriggerDeployment(7, 10, "1.0", 5, DateTimeOffset.UnixEpoch, 1, 1, "{}");
        _history.Setup(h => h.FindLatestSuccessfulAsync(2, 3, 4, null, default)).ReturnsAsync(source);
        _history.Setup(h => h.FindLatestSuccessfulAsync(2, 3, 6, null, default))
            .ReturnsAsync(source with { ReleaseId = destinationRelease, ChannelId = 9 });
        var definition = Definition(ProjectTriggerActions.DeployLatestRelease,
            $$""" "sourceEnvironmentId":4,"shouldRedeploy":{{(redeploy ? "true" : "false")}} """);

        var result = await DueAsync(definition);
        var item = result.Occurrences.Single();
        (item.SkipReason != null).ShouldBe(skipped);
        if (skipped) return;
        item.Action.ReleaseId.ShouldBe(10);
        item.Action.BaselineDeploymentId.ShouldBe(7);
        item.Action.ChannelId.ShouldBe(5);
        item.Action.EnvironmentId.ShouldBe(6);
    }

    [Fact]
    public async Task DeployLatestToEnvironmentUsesNewestReleaseAndChecksFirstPhase()
    {
        var definition = Definition(ProjectTriggerActions.DeployLatestReleaseToEnvironment, """ "channelId":5 """);
        var handler = new ScheduledDeploymentTriggerHandler(_data.Object, _history.Object, _packages.Object);
        await Should.ThrowAsync<ArgumentException>(() => handler.ValidateAsync(definition, default));
        _data.Setup(d => d.IsFirstPhaseEnvironmentAsync(2, 3, 5, 6, default)).ReturnsAsync(true);
        _data.Setup(d => d.GetLatestReleaseIdAsync(2, 3, 5, default)).ReturnsAsync(17);
        (await handler.ValidateAsync(definition, default)).DestinationEnvironmentId.ShouldBe(6);
        (await DueAsync(definition)).Occurrences.Single().Action.ReleaseId.ShouldBe(17);
    }

    [Fact]
    public async Task SecondsAreRecordedSeparatelyAndReplayedScansProduceNoMoreRuns()
    {
        var definition = Definition(ProjectTriggerActions.DeployNewRelease, """ "channelId":5 """, "*/15 * * * * *");
        var handler = new ScheduledDeploymentTriggerHandler(_data.Object, _history.Object, _packages.Object);
        var now = Instant("2026-12-07T08:01:00Z");
        var poll = await handler.PollAsync(definition, null, now, default);
        var result = await handler.EvaluateAsync(definition, poll with { WindowStart = now.AddMinutes(-1) }, null, default);

        result.Occurrences.Select(item => item.OccurrenceKey).Distinct().Count().ShouldBe(4);
        result.NextDueAt.ShouldBe(now.AddSeconds(15));
        _packages.Verify(p => p.PrepareAsync(definition, It.Is<TriggerActionPlan>(a => a.ChannelId == 5 && a.EnvironmentId == 6), default, null),
            Times.Once);
        (await handler.EvaluateAsync(definition, poll, result.NextCursor, default)).Occurrences.ShouldBeEmpty();

        var recovered = await handler.EvaluateAsync(definition, poll with { ObservedAt = now.AddDays(3).AddSeconds(5) },
            result.NextCursor, default);
        recovered.Occurrences.Single().OccurrenceKey.ShouldBe(FormattableString.Invariant($"schedule:{now.AddDays(3):O}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduledDeployment_SkipsWhenSameReleaseIsAlreadyActiveInDestination(bool shouldRedeploy)
    {
        var source = new SuccessfulTriggerDeployment(7, 10, "1.0", 5, DateTimeOffset.UnixEpoch, 1, 1, "{}");
        _history.Setup(h => h.FindLatestSuccessfulAsync(2, 3, 4, null, default)).ReturnsAsync(source);
        _data.Setup(d => d.HasActiveDeploymentAsync(2, 3, 6, 10, default)).ReturnsAsync(true);
        var definition = Definition(ProjectTriggerActions.DeployLatestRelease,
            $$""" "sourceEnvironmentId":4,"shouldRedeploy":{{(shouldRedeploy ? "true" : "false")}} """);

        var result = await DueAsync(definition);
        var item = result.Occurrences.Single();

        item.Action.ShouldBeNull();
        item.SkipReason.ShouldContain("already active");
    }

    [Fact]
    public async Task DeployNewRelease_PropagatesTransientFeedFailureSoObserverRetriesInsteadOfSkipping()
    {
        var definition = Definition(ProjectTriggerActions.DeployNewRelease, """ "channelId":5 """);
        _packages.Setup(p => p.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), default, null))
            .ThrowsAsync(new HttpRequestException("The bound feed could not list its versions: HTTP 503 Service Unavailable"));

        await Should.ThrowAsync<HttpRequestException>(() => DueAsync(definition));
    }

    [Fact]
    public async Task DeployNewRelease_ValidatesFirstPhaseAndPackagesAtWriteTime()
    {
        var definition = Definition(ProjectTriggerActions.DeployNewRelease, """ "channelId":5 """);
        var handler = new ScheduledDeploymentTriggerHandler(_data.Object, _history.Object, _packages.Object);

        await Should.ThrowAsync<ArgumentException>(() => handler.ValidateAsync(definition, default));

        _data.Setup(d => d.IsFirstPhaseEnvironmentAsync(2, 3, 5, 6, default)).ReturnsAsync(true);
        (await handler.ValidateAsync(definition, default)).DestinationEnvironmentId.ShouldBe(6);

        _packages.Setup(p => p.LoadInputsAsync(definition, It.Is<TriggerActionPlan>(a => a.ChannelId == 5), default))
            .ThrowsAsync(new TriggerActionRejectedException("Feed outside space"));
        await Should.ThrowAsync<ArgumentException>(() => handler.ValidateForWriteAsync(definition, default));

        _packages.Setup(p => p.LoadInputsAsync(definition, It.Is<TriggerActionPlan>(a => a.ChannelId == 5), default))
            .ReturnsAsync(new TriggerReleaseInputs([], []));
        await Should.NotThrowAsync(() => handler.ValidateForWriteAsync(definition, default));
    }

    [Fact]
    public void DeployNewRelease_RequestsExtendedReadBudget_WhilePromotionKeepsDefaultBudget()
    {
        var handler = new ScheduledDeploymentTriggerHandler(_data.Object, _history.Object, _packages.Object);

        handler.GetAdditionalReadBudget(Definition(ProjectTriggerActions.DeployNewRelease, """ "channelId":5 """))
            .ShouldBe(TimeSpan.FromSeconds(70));
        handler.GetAdditionalReadBudget(Definition(ProjectTriggerActions.DeployLatestRelease, """ "sourceEnvironmentId":4 """))
            .ShouldBe(TimeSpan.Zero);
        handler.GetAdditionalReadBudget(Definition(ProjectTriggerActions.DeployLatestReleaseToEnvironment, """ "channelId":5 """))
            .ShouldBe(TimeSpan.Zero);
    }

    private Task<TriggerEvaluation> DueAsync(ProjectTriggerDefinition definition)
    {
        var handler = new ScheduledDeploymentTriggerHandler(_data.Object, _history.Object, _packages.Object);
        var due = Instant("2026-12-07T08:00:00Z");
        return handler.EvaluateAsync(definition, new TriggerObservation("schedule", "{}", due) { WindowStart = due.AddSeconds(-1) }, null, default);
    }

    private static ProjectTriggerDefinition Definition(string action, string fields, string cron = "0 * * * * *")
        => new(3, 2, ProjectTriggerTypes.Scheduled, action,
            $$"""{"schemaVersion":1,"destinationEnvironmentId":6,{{fields}},"timeZoneId":"UTC","schedule":{"type":"CronExpression","expression":"{{cron}}"} }""");

    private static ScheduledDeploymentClock Clock(string schedule, string zone = "UTC")
        => new(ScheduledDeploymentTriggerHandler.ReadConfiguration($$"""{"schemaVersion":1,"timeZoneId":"{{zone}}","schedule":{{schedule}} }"""));

    private static DateTimeOffset Instant(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
}
