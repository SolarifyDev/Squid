using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Api.Authentication.ApiKey;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Requests.Account;
using Xunit;

namespace Squid.E2ETests.Authentication;

/// <summary>
/// High fidelity: API keys over HTTP against the production API host on a TestServer, real Postgres and real Redis — the 401 challenge's
/// reason header, keys in the current format authenticating end to end, and the legacy key list's masked fields.
/// </summary>
[Trait("Category", "E2E")]
public class ApiKeyHttpE2ETests : IClassFixture<ApiHostE2EFixture<ApiKeyHttpE2ETests>>
{
    private const string ProtectedPath = "/auth/api-keys";

    private readonly ApiHostE2EFixture<ApiKeyHttpE2ETests> _fixture;

    public ApiKeyHttpE2ETests(ApiHostE2EFixture<ApiKeyHttpE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task ExistingApiKey_StillAuthenticates()
    {
        using var response = await _fixture.Client.SendAsync(new ApiCall(HttpMethod.Get, ProtectedPath) { ApiKey = _fixture.Credentials.ApiKey }.ToRequest());

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    public enum RejectedKey
    {
        Expired,
        Disabled,
        Unknown
    }

    [Theory]
    [InlineData(RejectedKey.Expired, ApiKeyChallenge.ExpiredDescription)]
    [InlineData(RejectedKey.Disabled, ApiKeyChallenge.InvalidDescription)]
    [InlineData(RejectedKey.Unknown, ApiKeyChallenge.InvalidDescription)]
    public async Task RejectedKey_Gets401_WithTheReasonHeader_AndTheBearerChallengeIntact(RejectedKey rejected, string expectedDescription)
    {
        var key = await KeyInStateAsync(rejected);

        using var response = await _fixture.Client.SendAsync(new ApiCall(HttpMethod.Get, ProtectedPath) { ApiKey = key }.ToRequest());

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        Challenges(response).ShouldContain($"ApiKey error=\"invalid_token\", error_description=\"{expectedDescription}\"");
        Challenges(response).ShouldContain("Bearer", customMessage: "the JWT challenge must still be offered");
        (await response.Content.ReadAsStringAsync()).ShouldBeEmpty("the 401 body is unchanged");
    }

    [Fact]
    public async Task NoCredentials_Gets401_WithOnlyTheBearerChallenge()
    {
        using var response = await _fixture.Client.SendAsync(new ApiCall(HttpMethod.Get, ProtectedPath).ToRequest());

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        Challenges(response).ShouldBe(new[] { "Bearer" });
    }

    [Fact]
    public async Task NewFormatKey_AuthenticatesEndToEnd_AndIsListedWithItsNewFields()
    {
        var created = await _fixture.CreateApiKeyAsync(_fixture.Credentials.Jwt, "e2e new format", expiresInDays: 30);

        created.ApiKey.ShouldMatch("^API-[A-Z0-9]{32}$");

        var listed = await new ApiCall(HttpMethod.Get, ProtectedPath) { ApiKey = created.ApiKey }.SendAsync<GetMyApiKeysResponseData>(_fixture.Client);
        var key = listed.Data.ApiKeys.Single(k => k.Id == created.Id);

        key.Hint.ShouldBe(created.ApiKey[..8]);
        key.MaskedKey.ShouldBe($"{key.Hint}****");
        key.ExpiresAt.ShouldNotBeNull();
        key.IsExpired.ShouldBeFalse();
        key.LastUsedAt.ShouldNotBeNull(customMessage: "listing with the key is a use of it");
    }

    private async Task<string> KeyInStateAsync(RejectedKey rejected) => rejected switch
    {
        RejectedKey.Expired => await CreateExpiredKeyAsync(),
        RejectedKey.Disabled => _fixture.Credentials.DisabledApiKey,
        _ => _fixture.Credentials.UnknownApiKey
    };

    private async Task<string> CreateExpiredKeyAsync()
    {
        var created = await _fixture.CreateApiKeyAsync(_fixture.Credentials.Jwt, "will expire", expiresInDays: 1);

        await _fixture.Run<IRepository>(repository => repository.ExecuteUpdateAsync<UserAccountApiKey>(k => k.Id == created.Id, s => s.SetProperty(k => k.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))));

        return created.ApiKey;
    }

    private static string[] Challenges(HttpResponseMessage response) => response.Headers.WwwAuthenticate.Select(h => h.ToString()).ToArray();
}
