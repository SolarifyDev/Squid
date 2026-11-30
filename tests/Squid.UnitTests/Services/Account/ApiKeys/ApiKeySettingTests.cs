using Squid.Core.Settings.ApiKeys;

namespace Squid.UnitTests.Services.Account.ApiKeys;

public class ApiKeySettingTests
{
    [Fact]
    public void LastUsedWriteInterval_DefaultsToOneHour()
    {
        ApiKeySetting.DefaultLastUsedWriteIntervalMinutes.ShouldBe(60);
        new ApiKeySetting().LastUsedWriteInterval.ShouldBe(TimeSpan.FromHours(1));
    }
}
