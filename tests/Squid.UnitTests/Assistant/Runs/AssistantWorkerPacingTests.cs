using System.Linq;
using Squid.Api.Assistant.Runs;
using Autofac;
using Squid.Message.Models.Assistant;
using Squid.Core.Services.Assistant.Settings;

namespace Squid.UnitTests.Assistant.Runs;

public class AssistantWorkerPacingTests
{
    [Fact]
    public void Backoff_StartsAtTheClaimPoll_DoublesWithEveryEmptyClaim_AndStopsAtTheMaximum()
    {
        var backoff = new AssistantClaimBackoff();

        Enumerable.Range(0, 7).Select(_ => backoff.OnEmpty().TotalMilliseconds).ShouldBe([500d, 1000d, 2000d, 4000d, 5000d, 5000d, 5000d]);
    }

    [Fact]
    public void Backoff_StartsOverAfterAClaimFoundARun()
    {
        var backoff = new AssistantClaimBackoff();

        backoff.OnEmpty();
        backoff.OnEmpty();
        backoff.OnEmpty();
        backoff.OnFound();

        backoff.OnEmpty().ShouldBe(AssistantRunTimings.ClaimPoll);
        backoff.OnEmpty().TotalMilliseconds.ShouldBe(1000);
    }

    [Fact]
    public void TheBounds_AreTheAgreedOnes()
    {
        AssistantRunTimings.ClaimPoll.ShouldBe(TimeSpan.FromMilliseconds(500));
        AssistantRunTimings.ClaimPollMax.ShouldBe(TimeSpan.FromSeconds(5));
        AssistantRunTimings.SettingsCacheTtl.ShouldBe(TimeSpan.FromSeconds(10));
    }

    private sealed class Clock
    {
        public DateTime Now { get; set; } = new(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);
    }

    [Fact]
    public async Task SettingsCache_ReadsOncePerInterval_NotOncePerPoll()
    {
        var clock = new Clock();
        var reads = 0;
        var cache = new AssistantWorkerSettingsCache(_ => Task.FromResult(new AssistantWorkerSettings(true, ++reads)), () => clock.Now);

        for (var i = 0; i < 20; i++)
        {
            await cache.GetAsync(CancellationToken.None);

            clock.Now += TimeSpan.FromMilliseconds(400);
        }

        reads.ShouldBe(1, "20 polls over 8 seconds read the settings once");

        clock.Now += TimeSpan.FromSeconds(10);

        (await cache.GetAsync(CancellationToken.None)).MaxConcurrent.ShouldBe(2);
        reads.ShouldBe(2);
    }

    private static AssistantModelStatus Status(bool enabled, int concurrent, bool tested) => new(enabled, AssistantModelOptionCatalog.Resolve(new AssistantModelOptions { MaxConcurrentRuns = concurrent }), tested);

    [Theory]
    [InlineData(false, false, 3)]
    [InlineData(true, true, 5)]
    public void SettingsCache_ReadsTheSettingsRow_OnlyAnEnabledOneIsOn(bool storedEnabled, bool expectedEnabled, int concurrent)
    {
        var settings = AssistantWorkerSettingsCache.From(Status(storedEnabled, concurrent, false));

        settings.ShouldBe(new AssistantWorkerSettings(expectedEnabled, concurrent));
    }

    [Fact]
    public void NoSettingsRow_IsOff_WithTheDefaultConcurrency()
    {
        AssistantWorkerSettingsCache.From(null).ShouldBe(new AssistantWorkerSettings(false, 10), "the code default is 10 concurrent runs per replica");
    }

    [Theory]
    [InlineData(true, 4)]
    [InlineData(false, 3)]
    public async Task TheWorkersPoll_ReadsTheStatus_AndNeverTheDecryptingProvider(bool enabled, int concurrent)
    {
        var provider = new Mock<IAssistantModelDataProvider>(MockBehavior.Strict);
        var reader = new Mock<IAssistantModelStatusReader>();
        reader.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Status(enabled, concurrent, true));
        var builder = new ContainerBuilder();
        builder.RegisterInstance(provider.Object);
        builder.RegisterInstance(reader.Object);
        builder.RegisterInstance(new Mock<Squid.Core.Services.Assistant.Runners.IAssistantRunnerStore>().Object);
        await using var root = builder.Build();

        var settings = await AssistantRunWorker.LoadSettingsAsync(root, CancellationToken.None);

        settings.ShouldBe(new AssistantWorkerSettings(enabled, concurrent));
        provider.VerifyNoOtherCalls();
    }

    // The worker looks after "My computer" (settling approvals, ending runs whose computer went away) only while it is allowed and a computer is paired: an install with none reads nothing more than it did.
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task TheWorker_LooksAfterLocalEngines_OnlyWhileTheyAreAllowedAndAComputerIsPaired(bool allowed, bool paired, bool expected)
    {
        var reader = new Mock<IAssistantModelStatusReader>();
        var runners = new Mock<Squid.Core.Services.Assistant.Runners.IAssistantRunnerStore>();
        var limits = Squid.Core.Services.Assistant.Settings.AssistantModelOptionCatalog.Resolve(new Squid.Message.Models.Assistant.AssistantModelOptions { AllowLocalEngines = allowed });

        reader.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantModelStatus(false, limits, false));
        runners.Setup(r => r.AnyActiveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(paired);

        var builder = new ContainerBuilder();
        builder.RegisterInstance(reader.Object);
        builder.RegisterInstance(runners.Object);
        await using var root = builder.Build();

        (await AssistantRunWorker.LoadSettingsAsync(root, CancellationToken.None)).LocalEngines.ShouldBe(expected);
        runners.Verify(r => r.AnyActiveAsync(It.IsAny<CancellationToken>()), allowed ? Times.Once : Times.Never);
    }
}
