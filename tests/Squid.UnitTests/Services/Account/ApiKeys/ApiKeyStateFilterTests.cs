using System.Linq;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Message.Enums.Account;

namespace Squid.UnitTests.Services.Account.ApiKeys;

public class ApiKeyStateFilterTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(null, -1.0, true)]
    [InlineData(ApiKeyState.Active, null, true)]          // never expires
    [InlineData(ApiKeyState.Active, 1.0, true)]
    [InlineData(ApiKeyState.Active, 0.0, false)]          // expired from its expiry instant on, as authentication decides
    [InlineData(ApiKeyState.Active, -1.0, false)]
    [InlineData(ApiKeyState.Expired, null, false)]
    [InlineData(ApiKeyState.Expired, 0.0, true)]
    [InlineData(ApiKeyState.Expired, -1.0, true)]
    [InlineData(ApiKeyState.Expired, 1.0, false)]
    [InlineData(ApiKeyState.Expiring, null, false)]       // a key that never expires is never expiring
    [InlineData(ApiKeyState.Expiring, 0.0, false)]        // already expired
    [InlineData(ApiKeyState.Expiring, 0.5, true)]
    [InlineData(ApiKeyState.Expiring, 7.0, true)]         // exactly at the window's end
    [InlineData(ApiKeyState.Expiring, 7.5, false)]        // beyond the window
    public void For_KeepsExactlyTheKeysInThatState(ApiKeyState? state, double? expiresInDays, bool expectedKept)
    {
        var key = new UserAccountApiKey { ExpiresAt = expiresInDays.HasValue ? Now.AddDays(expiresInDays.Value) : null };

        var kept = new[] { key }.AsQueryable().Where(ApiKeyStateFilter.For(state, 7, Now)).Any();

        kept.ShouldBe(expectedKept);
    }

    [Fact]
    public void For_AgreesWithAuthenticationOnWhatIsExpired()
    {
        foreach (var offset in new double?[] { null, -1, 0, 1 })
        {
            var expiresAt = offset.HasValue ? Now.AddDays(offset.Value) : (DateTimeOffset?)null;
            var key = new UserAccountApiKey { ExpiresAt = expiresAt };

            ApiKeyStateFilter.For(ApiKeyState.Expired, 7, Now).Compile()(key).ShouldBe(ApiKeyExpiry.IsExpired(expiresAt, Now));
            ApiKeyStateFilter.For(ApiKeyState.Active, 7, Now).Compile()(key).ShouldBe(!ApiKeyExpiry.IsExpired(expiresAt, Now));
        }
    }
}
