using Squid.Core.Services.Account.ApiKeys;

namespace Squid.UnitTests.Services.Account.ApiKeys;

public class ApiKeyExpiryTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null, false)]          // never expires
    [InlineData(-3600, true)]          // expired an hour ago
    [InlineData(-1, true)]             // expired a second ago
    [InlineData(0, true)]              // expires exactly now
    [InlineData(1, false)]             // expires in a second
    [InlineData(86400, false)]         // expires tomorrow
    public void IsExpired_DecisionTable(int? secondsFromNow, bool expected)
    {
        DateTimeOffset? expiresAt = secondsFromNow.HasValue ? Now.AddSeconds(secondsFromNow.Value) : null;

        ApiKeyExpiry.IsExpired(expiresAt, Now).ShouldBe(expected);
    }

    [Theory]
    [InlineData(null, null, null)]     // neither given → never expires
    [InlineData(3, null, 3)]           // explicit date kept
    [InlineData(null, 30, 30)]         // days counted from now
    public void Resolve_DecisionTable(int? explicitDaysFromNow, int? expiresInDays, int? expectedDaysFromNow)
    {
        DateTimeOffset? expiresAt = explicitDaysFromNow.HasValue ? Now.AddDays(explicitDaysFromNow.Value) : null;
        DateTimeOffset? expected = expectedDaysFromNow.HasValue ? Now.AddDays(expectedDaysFromNow.Value) : null;

        ApiKeyExpiry.Resolve(expiresAt, expiresInDays, Now).ShouldBe(expected);
    }
}
