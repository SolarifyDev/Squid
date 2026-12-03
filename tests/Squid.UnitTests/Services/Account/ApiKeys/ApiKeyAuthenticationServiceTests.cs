using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Caching;
using Squid.Core.Settings.ApiKeys;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Account;

namespace Squid.UnitTests.Services.Account.ApiKeys;

public class ApiKeyAuthenticationServiceTests
{
    private static readonly string RawKey = SampleApiKeys.Current;

    private readonly Mock<IRepository> _repository = new();
    private readonly Mock<IAccountService> _accountService = new();
    private readonly Mock<ICacheManager> _cacheManager = new();
    private readonly List<UserAccountApiKey> _rows = new();
    private readonly ApiKeyAuthenticationService _sut;

    public ApiKeyAuthenticationServiceTests()
    {
        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>())).Returns((Expression<Func<UserAccountApiKey, bool>> predicate) => _rows.AsQueryable().Where(predicate).BuildMock());
        _accountService.Setup(a => a.GetByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new UserAccountDto { Id = 7, UserName = "alice" });

        _sut = new ApiKeyAuthenticationService(_repository.Object, _accountService.Object, _cacheManager.Object, new ApiKeyUsageGate(new ApiKeySetting()));
    }

    [Fact]
    public async Task CacheHit_ActiveUnexpiredKey_ReturnsOwner()
    {
        GivenCached(Identity(expiresAt: null));

        var user = await _sut.AuthenticateAsync(RawKey);

        user.ShouldNotBeNull();
        user.Id.ShouldBe(7);
    }

    [Fact]
    public async Task CacheHit_ExpiredKey_IsRejected()
    {
        GivenCached(Identity(expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1)));

        var user = await _sut.AuthenticateAsync(RawKey);

        user.ShouldBeNull(customMessage: "an expired key must not authenticate even when its cached entry is still alive");
    }

    [Fact]
    public async Task CacheHit_DisabledOwner_IsRejectedAndEvicted()
    {
        var identity = Identity(expiresAt: null);
        identity.User.IsDisabled = true;
        GivenCached(identity);

        var user = await _sut.AuthenticateAsync(RawKey);

        user.ShouldBeNull();
        _cacheManager.Verify(c => c.RemoveAsync(ApiKeyCacheKeys.ForRawKey(RawKey), It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Cache_IsKeyedByHash_NeverByTheRawKey()
    {
        GivenCached(Identity(expiresAt: null));

        await _sut.AuthenticateAsync(RawKey);

        _cacheManager.Verify(c => c.GetOrAddAsync(It.Is<string>(k => !k.Contains(RawKey) && k == ApiKeyCacheKeys.ForRawKey(RawKey)), It.IsAny<Func<string, Task<ApiKeyIdentityDto>>>(), It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CacheMiss_FindsTheKeyByTheHashOfThePresentedValue()
    {
        GivenCacheMiss();
        _rows.Add(new UserAccountApiKey { Id = 3, UserAccountId = 7, ApiKey = "placeholder", KeyHash = ApiKeyMaterial.Hash(RawKey), KeyHint = SampleApiKeys.CurrentHint });

        var user = await _sut.AuthenticateAsync(RawKey);

        user.ShouldNotBeNull();
        user.Id.ShouldBe(7);
    }

    [Theory]
    [InlineData(ApiKeyKind.User)]
    [InlineData(ApiKeyKind.Bootstrap)]
    [InlineData(ApiKeyKind.AiAgent)]
    public async Task CacheMiss_TheIdentityCarriesTheKeysKind(ApiKeyKind kind)
    {
        GivenCacheMiss();
        _rows.Add(new UserAccountApiKey { Id = 3, UserAccountId = 7, ApiKey = "placeholder", KeyHash = ApiKeyMaterial.Hash(RawKey), KeyHint = SampleApiKeys.CurrentHint, Kind = kind });

        var result = await _sut.AuthenticateKeyAsync(RawKey);

        result.Outcome.ShouldBe(ApiKeyAuthenticationOutcome.Authenticated);
        result.Identity.Kind.ShouldBe(kind);
    }

    [Fact]
    public async Task CacheMiss_PlaintextColumnMatch_WithoutHashMatch_IsNotEnough()
    {
        GivenCacheMiss();
        _rows.Add(new UserAccountApiKey { Id = 3, UserAccountId = 7, ApiKey = RawKey, KeyHash = ApiKeyMaterial.Hash("something else") });

        var user = await _sut.AuthenticateAsync(RawKey);

        user.ShouldBeNull();
    }

    [Fact]
    public async Task CacheMiss_DisabledKey_IsNotFound()
    {
        GivenCacheMiss();
        _rows.Add(new UserAccountApiKey { Id = 3, UserAccountId = 7, KeyHash = ApiKeyMaterial.Hash(RawKey), IsDisabled = true });

        var user = await _sut.AuthenticateAsync(RawKey);

        user.ShouldBeNull();
    }

    [Fact]
    public async Task SuccessfulUse_RecordsLastUsedOnce_WithinTheInterval()
    {
        GivenCached(Identity(expiresAt: null));

        await _sut.AuthenticateAsync(RawKey);
        await _sut.AuthenticateAsync(RawKey);

        _repository.Verify(r => r.ExecuteUpdateAsync(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>(), It.IsAny<Expression<Func<SetPropertyCalls<UserAccountApiKey>, SetPropertyCalls<UserAccountApiKey>>>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task LastUsedWriteFailure_DoesNotFailAuthentication()
    {
        GivenCached(Identity(expiresAt: null));
        _repository.Setup(r => r.ExecuteUpdateAsync(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>(), It.IsAny<Expression<Func<SetPropertyCalls<UserAccountApiKey>, SetPropertyCalls<UserAccountApiKey>>>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("db down"));

        var user = await _sut.AuthenticateAsync(RawKey);

        user.ShouldNotBeNull();
    }

    public enum KeyState
    {
        Active,
        Expired,
        DisabledOwner,
        ExpiredWithDisabledOwner,
        Unknown
    }

    [Theory]
    [InlineData(KeyState.Active, ApiKeyAuthenticationOutcome.Authenticated)]
    [InlineData(KeyState.Expired, ApiKeyAuthenticationOutcome.Expired)]
    [InlineData(KeyState.DisabledOwner, ApiKeyAuthenticationOutcome.Rejected)]
    [InlineData(KeyState.ExpiredWithDisabledOwner, ApiKeyAuthenticationOutcome.Rejected)]   // expiry is only told to the holder of a key whose owner may use it
    [InlineData(KeyState.Unknown, ApiKeyAuthenticationOutcome.Rejected)]
    public async Task AuthenticateKeyAsync_ReportsTheOutcome_AndTheKeyOnlyWhenAuthenticated(KeyState state, ApiKeyAuthenticationOutcome expected)
    {
        GivenCached(IdentityIn(state));

        var result = await _sut.AuthenticateKeyAsync(RawKey);

        result.Outcome.ShouldBe(expected);

        if (expected == ApiKeyAuthenticationOutcome.Authenticated) result.Identity.KeyId.ShouldBe(3);
        else result.Identity.ShouldBeNull();
    }

    private static ApiKeyIdentityDto IdentityIn(KeyState state)
    {
        if (state == KeyState.Unknown) return null;

        var expired = state is KeyState.Expired or KeyState.ExpiredWithDisabledOwner;
        var identity = Identity(expiresAt: expired ? DateTimeOffset.UtcNow.AddMinutes(-1) : null);

        identity.User.IsDisabled = state is KeyState.DisabledOwner or KeyState.ExpiredWithDisabledOwner;

        return identity;
    }

    private static ApiKeyIdentityDto Identity(DateTimeOffset? expiresAt) => new() { KeyId = 3, KeyHint = SampleApiKeys.CurrentHint, ExpiresAt = expiresAt, User = new UserAccountDto { Id = 7, UserName = "alice" } };

    private void GivenCached(ApiKeyIdentityDto identity)
    {
        _cacheManager.Setup(c => c.GetOrAddAsync(It.IsAny<string>(), It.IsAny<Func<string, Task<ApiKeyIdentityDto>>>(), It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>())).ReturnsAsync(identity);
    }

    private void GivenCacheMiss()
    {
        _cacheManager.Setup(c => c.GetOrAddAsync(It.IsAny<string>(), It.IsAny<Func<string, Task<ApiKeyIdentityDto>>>(), It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>())).Returns((string key, Func<string, Task<ApiKeyIdentityDto>> load, ICachingSetting _, CancellationToken _) => load(key));
    }
}
