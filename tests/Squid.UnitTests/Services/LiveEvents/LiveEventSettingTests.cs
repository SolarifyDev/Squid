using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Squid.Core.Settings.LiveEvents;

namespace Squid.UnitTests.Services.LiveEvents;

public class LiveEventSettingTests
{
    // An operator's appsettings names these keys: renaming one silently brings its default back.
    [Fact]
    public void TheSection_OverridesEveryDefault()
    {
        var setting = SettingOf("7", "FallbackReadMilliseconds", "MinReadGapMilliseconds", "RememberedLines", "ViewerQueueKilobytes", "StreamsPerPerson", "KeepAliveMilliseconds", "AccessCheckMilliseconds");

        ShouldHave(setting, TimeSpan.FromMilliseconds(7), TimeSpan.FromMilliseconds(7), 7, 7 * 1024, 7, TimeSpan.FromMilliseconds(7), TimeSpan.FromMilliseconds(7));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("-5")]
    public void WithoutAUsableValue_TheDefaultsHold(string value)
    {
        var setting = value == null ? SettingOf(null) : SettingOf(value, "FallbackReadMilliseconds", "MinReadGapMilliseconds", "RememberedLines", "ViewerQueueKilobytes", "StreamsPerPerson", "KeepAliveMilliseconds", "AccessCheckMilliseconds");

        ShouldHave(setting, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(100), 2000, 4096 * 1024, 20, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30));
    }

    private static LiveEventSetting SettingOf(string value, params string[] keys) => new(new ConfigurationBuilder().AddInMemoryCollection(keys.Select(key => new KeyValuePair<string, string>($"LiveEvents:{key}", value))).Build());

    private static void ShouldHave(LiveEventSetting setting, TimeSpan fallback, TimeSpan gap, int lines, long queue, int streams, TimeSpan keepAlive, TimeSpan accessCheck) => setting.ShouldSatisfyAllConditions(
        s => s.FallbackRead.ShouldBe(fallback),
        s => s.MinReadGap.ShouldBe(gap),
        s => s.LineLimit.ShouldBe(lines),
        s => s.QueueLimit.ShouldBe(queue),
        s => s.StreamLimit.ShouldBe(streams),
        s => s.KeepAlive.ShouldBe(keepAlive),
        s => s.AccessCheck.ShouldBe(accessCheck));
}
