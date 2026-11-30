using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Packages.BuiltIn.Retention;

namespace Squid.UnitTests.Services.Packages.BuiltIn.Retention;

/// <summary>Retention lives as additive keys in the built-in feed's properties; what is not there means keep forever, as it always did.</summary>
public class BuiltInRetentionSettingsTests
{
    private static ExternalFeed Feed(string properties) => new() { Properties = properties };

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"StoreId\":\"3\"}")]
    [InlineData("not json")]
    [InlineData("{\"RetentionKeepForever\":\"false\"}")]
    [InlineData("{\"RetentionKeepForever\":\"false\",\"RetentionDays\":\"0\"}")]
    [InlineData("{\"RetentionKeepForever\":\"false\",\"RetentionDays\":\"abc\"}")]
    [InlineData("{\"RetentionKeepForever\":\"false\",\"RetentionDays\":\"99999\"}")]
    public void Read_DefaultsToKeepForever_WhenNothingUsableIsConfigured(string properties)
    {
        var settings = BuiltInRetentionProperties.Read(Feed(properties));

        settings.KeepForever.ShouldBeTrue();
        settings.Days.ShouldBeNull();
    }

    [Fact]
    public void Read_ReturnsTheDays_WhenRetentionIsEnabled()
    {
        var settings = BuiltInRetentionProperties.Read(Feed("{\"RetentionKeepForever\":\"false\",\"RetentionDays\":\"45\"}"));

        settings.KeepForever.ShouldBeFalse();
        settings.Days.ShouldBe(45);
    }

    [Fact]
    public void Write_KeepsEveryOtherKey_AndRoundTrips()
    {
        var feed = Feed(BuiltInRetentionProperties.Write(Feed("{\"StoreId\":\"3\"}"), keepForever: false, days: 14));

        ExternalFeedProperties.GetString(feed, "StoreId").ShouldBe("3");
        BuiltInRetentionProperties.Read(feed).Days.ShouldBe(14);
    }

    [Fact]
    public void Write_KeepForever_DropsTheDays()
    {
        var enabled = Feed(BuiltInRetentionProperties.Write(Feed(null), keepForever: false, days: 14));
        var disabled = Feed(BuiltInRetentionProperties.Write(enabled, keepForever: true, days: 14));

        var settings = BuiltInRetentionProperties.Read(disabled);

        settings.KeepForever.ShouldBeTrue();
        settings.Days.ShouldBeNull();
    }

    [Fact]
    public void Read_ParsesTheLastRunThatTheRunRecordedAsTextProperties()
    {
        var feed = Feed("{\"RetentionKeepForever\":\"false\",\"RetentionDays\":\"14\",\"RetentionLastRunDate\":\"2026-06-30T03:00:00.0000000+00:00\",\"RetentionLastRunDeletedCount\":\"7\"}");

        var settings = BuiltInRetentionProperties.Read(feed);

        settings.LastRunDate.ShouldBe(new DateTimeOffset(2026, 6, 30, 3, 0, 0, TimeSpan.Zero));
        settings.LastRunDeletedCount.ShouldBe(7);
    }

    [Fact]
    public void PropertyKeys_ArePinned_BecauseTheyAreStoredData()
    {
        BuiltInRetentionProperties.KeepForeverKey.ShouldBe("RetentionKeepForever");
        BuiltInRetentionProperties.DaysKey.ShouldBe("RetentionDays");
        BuiltInRetentionProperties.LastRunDateKey.ShouldBe("RetentionLastRunDate");
        BuiltInRetentionProperties.LastRunDeletedCountKey.ShouldBe("RetentionLastRunDeletedCount");
    }
}
