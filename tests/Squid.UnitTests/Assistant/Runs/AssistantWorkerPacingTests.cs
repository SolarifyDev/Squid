using System.Linq;
using Squid.Api.Assistant.Runs;
using Squid.Core.Persistence.Entities.Assistant;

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

    [Theory]
    [InlineData(false, false, 3)]
    [InlineData(true, true, 5)]
    public void SettingsCache_ReadsTheSettingsRow_OnlyAnEnabledOneIsOn(bool storedEnabled, bool expectedEnabled, int concurrent)
    {
        var settings = AssistantWorkerSettingsCache.From(new AssistantModelSettings { Enabled = storedEnabled, MaxConcurrentConversations = concurrent });

        settings.ShouldBe(new AssistantWorkerSettings(expectedEnabled, concurrent));
    }

    [Fact]
    public void NoSettingsRow_IsOff_WithTheDefaultConcurrency()
    {
        AssistantWorkerSettingsCache.From(null).ShouldBe(new AssistantWorkerSettings(false, 3));
    }
}
