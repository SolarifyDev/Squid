using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Shouldly;
using Squid.Api.Authentication.ApiKey;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Commands.Account;
using Squid.Message.Requests.Account;
using Squid.Message.Response;
using Xunit;

namespace Squid.E2ETests.Authentication;

/// <summary>
/// High fidelity: API keys over HTTP against the production API host on a TestServer, real Postgres and real Redis — the 401 challenge's
/// reason header, keys in the current format authenticating end to end, and the key-management routes' validation and listing shape.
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
        var body = await response.Content.ReadFromJsonAsync<SquidResponse>(ApiCall.Json);
        body.ShouldNotBeNull();
        body.Code.ShouldBe(HttpStatusCode.Unauthorized);
        body.Msg.ShouldBe("Unauthorized");
    }

    [Fact]
    public async Task NoCredentials_Gets401_WithOnlyTheBearerChallenge()
    {
        using var response = await _fixture.Client.SendAsync(new ApiCall(HttpMethod.Get, ProtectedPath).ToRequest());

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        Challenges(response).ShouldBe(new[] { "Bearer" });
    }

    [Fact]
    public async Task NewFormatKey_CreatedThroughTheApi_AuthenticatesEndToEnd_AndIsListedWithItsNewFields()
    {
        var created = await CreateKeyAsync(new CreateApiKeyCommand { Description = "e2e new format", ExpiresInDays = 30 });

        created.Code.ShouldBe(HttpStatusCode.OK);
        created.Data.ApiKey.ShouldMatch("^API-[A-Z0-9]{32}$");

        var listed = await new ApiCall(HttpMethod.Get, ProtectedPath) { ApiKey = created.Data.ApiKey }.SendAsync<GetMyApiKeysResponseData>(_fixture.Client);
        var key = listed.Data.ApiKeys.Single(k => k.Id == created.Data.Id);

        key.Hint.ShouldBe(created.Data.ApiKey[..8]);
        key.MaskedKey.ShouldBe($"{key.Hint}****");
        key.ExpiresAt.ShouldNotBeNull();
        key.IsExpired.ShouldBeFalse();
        key.LastUsedAt.ShouldNotBeNull(customMessage: "listing with the key is a use of it");
    }

    [Theory]
    [InlineData(true, 30, 0)]     // both expiry fields
    [InlineData(true, null, -1)]  // a date in the past
    [InlineData(false, 0, 0)]     // zero days
    public async Task CreateKey_InvalidExpiry_ReturnsTheValidationEnvelope(bool withDate, int? expiresInDays, int dateOffsetDays)
    {
        var command = new CreateApiKeyCommand { Description = "invalid expiry", ExpiresInDays = expiresInDays, ExpiresAt = withDate ? DateTimeOffset.UtcNow.AddDays(dateOffsetDays == 0 ? 10 : dateOffsetDays) : null };

        using var request = new ApiCall(HttpMethod.Post, ProtectedPath) { Jwt = _fixture.Credentials.Jwt, Body = command }.ToRequest();
        using var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadFromJsonAsync<SquidResponse<CreateApiKeyResponseData>>(ApiCall.Json);
        body.ShouldNotBeNull();
        body.Code.ShouldBe(HttpStatusCode.BadRequest);
        body.Data.ShouldBeNull();
    }

    private Task<Squid.Message.Response.SquidResponse<CreateApiKeyResponseData>> CreateKeyAsync(CreateApiKeyCommand command) => new ApiCall(HttpMethod.Post, ProtectedPath) { Jwt = _fixture.Credentials.Jwt, Body = command }.SendAsync<CreateApiKeyResponseData>(_fixture.Client);

    private async Task<string> KeyInStateAsync(RejectedKey rejected) => rejected switch
    {
        RejectedKey.Expired => await CreateExpiredKeyAsync(),
        RejectedKey.Disabled => _fixture.Credentials.DisabledApiKey,
        _ => _fixture.Credentials.UnknownApiKey
    };

    private async Task<string> CreateExpiredKeyAsync()
    {
        var created = await CreateKeyAsync(new CreateApiKeyCommand { Description = "will expire", ExpiresInDays = 1 });

        await _fixture.Run<IRepository>(repository => repository.ExecuteUpdateAsync<UserAccountApiKey>(k => k.Id == created.Data.Id, s => s.SetProperty(k => k.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))));

        return created.Data.ApiKey;
    }

    private static string[] Challenges(HttpResponseMessage response) => response.Headers.WwwAuthenticate.Select(h => h.ToString()).ToArray();
}
