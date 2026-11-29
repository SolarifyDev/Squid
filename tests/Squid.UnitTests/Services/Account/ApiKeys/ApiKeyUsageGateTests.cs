using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Settings.ApiKeys;

namespace Squid.UnitTests.Services.Account.ApiKeys;

public class ApiKeyUsageGateTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly ApiKeyUsageGate _gate = new(new ApiKeySetting());

    [Theory]
    [InlineData(1, 59, false)]   // same key inside the interval → no write
    [InlineData(1, 60, true)]    // same key once the interval has passed → write again
    [InlineData(2, 1, true)]     // a different key is gated on its own
    public void TryOpen_AfterAFirstUse(int secondKeyId, int minutesLater, bool expected)
    {
        _gate.TryOpen(1, T0).ShouldBeTrue();

        _gate.TryOpen(secondKeyId, T0.AddMinutes(minutesLater)).ShouldBe(expected);
    }
}
