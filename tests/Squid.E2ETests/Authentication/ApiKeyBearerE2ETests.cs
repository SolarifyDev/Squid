using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Shouldly;
using Squid.Api.Authentication.ApiKey;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Authentication;

/// <summary>
/// High fidelity: an API key sent as <c>Authorization: Bearer API-…</c> against the production API host on a TestServer (JwtBearer and the ApiKey
/// scheme behind the default policy, the real key lookup over real Redis and an isolated Postgres). The key authenticates on a canonical route exactly
/// as it does in <c>X-API-KEY</c>; a rejected one gets the same 401 and challenge; JWTs, valid or not, are handled by JwtBearer as before; and with both
/// headers the <c>X-API-KEY</c> decides, as it always has.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class ApiKeyBearerE2ETests : IClassFixture<ApiHostE2EFixture<ApiKeyBearerE2ETests>>
{
    private const string CanonicalPath = "/api/v2/users/me/api-keys";

    private readonly ApiHostE2EFixture<ApiKeyBearerE2ETests> _fixture;

    public ApiKeyBearerE2ETests(ApiHostE2EFixture<ApiKeyBearerE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public enum RejectedKey
    {
        Expired,
        Disabled,
        Unknown
    }

    [Fact]
    public async Task KeyAsBearer_OnACanonicalRoute_AnswersExactlyAsInTheHeader_AndCountsAsAUse()
    {
        var key = await CreateKeyAsync();

        var asBearer = await SendAsync(new ApiCall(HttpMethod.Get, CanonicalPath) { BearerApiKey = key.Raw });
        var asHeader = await SendAsync(new ApiCall(HttpMethod.Get, CanonicalPath) { ApiKey = key.Raw });

        asBearer.Status.ShouldBe(HttpStatusCode.OK, asBearer.Raw);
        asHeader.Status.ShouldBe(HttpStatusCode.OK, asHeader.Raw);
        KeyIds(asBearer).ShouldBe(KeyIds(asHeader), "the same caller, so the same keys");
        Listed(asBearer, key.Id)["lastUsedAt"].ShouldNotBeNull("authenticating with the bearer key is a use of it");
    }

    [Theory]
    [InlineData(RejectedKey.Expired, ApiKeyChallenge.ExpiredDescription)]
    [InlineData(RejectedKey.Disabled, ApiKeyChallenge.InvalidDescription)]
    [InlineData(RejectedKey.Unknown, ApiKeyChallenge.InvalidDescription)]
    public async Task RejectedKeyAsBearer_Gets401_WithTheSameChallengeAsInTheHeader(RejectedKey rejected, string expectedDescription)
    {
        var key = await KeyInStateAsync(rejected);

        var asBearer = await SendAsync(new ApiCall(HttpMethod.Get, CanonicalPath) { BearerApiKey = key });
        var asHeader = await SendAsync(new ApiCall(HttpMethod.Get, CanonicalPath) { ApiKey = key });

        asBearer.Status.ShouldBe(HttpStatusCode.Unauthorized);
        asBearer.Challenges.ShouldBe(asHeader.Challenges, "a bearer key is rejected exactly like an X-API-KEY");
        asBearer.Challenges.ShouldBe(["Bearer", $"ApiKey error=\"invalid_token\", error_description=\"{expectedDescription}\""], "JwtBearer offers its plain challenge, with no invalid_token error of its own");
        asBearer.Raw.ShouldBe(asHeader.Raw, "the 401 body is unchanged");
    }

    [Fact]
    public async Task Jwt_StillAuthenticates_AndAMalformedOneIsStillJwtBearersToReject()
    {
        var valid = await SendAsync(new ApiCall(HttpMethod.Get, CanonicalPath) { Jwt = _fixture.Credentials.Jwt });
        var malformed = await SendAsync(new ApiCall(HttpMethod.Get, CanonicalPath) { Jwt = "not-a-jwt" });

        valid.Status.ShouldBe(HttpStatusCode.OK, valid.Raw);
        malformed.Status.ShouldBe(HttpStatusCode.Unauthorized);
        malformed.Challenges.ShouldContain(c => c.StartsWith("Bearer error=\"invalid_token\"", StringComparison.Ordinal), "JwtBearer still validates every token that is not an API key");
    }

    [Fact]
    public async Task BothHeaders_ValidXApiKeyWithAnUnknownBearerKey_AuthenticatesWithTheHeader()
    {
        var key = await CreateKeyAsync();

        var both = await SendAsync(new ApiCall(HttpMethod.Get, CanonicalPath) { ApiKey = key.Raw, BearerApiKey = ApiKeyMaterial.Generate() });

        both.Status.ShouldBe(HttpStatusCode.OK, both.Raw);
        Listed(both, key.Id).ShouldNotBeNull();
    }

    [Fact]
    public async Task BothHeaders_UnknownXApiKeyWithAValidBearerKey_IsRejected_AsItWasBefore()
    {
        var key = await CreateKeyAsync();

        var both = await SendAsync(new ApiCall(HttpMethod.Get, CanonicalPath) { ApiKey = ApiKeyMaterial.Generate(), BearerApiKey = key.Raw });

        both.Status.ShouldBe(HttpStatusCode.Unauthorized);
        both.Challenges.ShouldContain($"ApiKey error=\"invalid_token\", error_description=\"{ApiKeyChallenge.InvalidDescription}\"");
    }

    private sealed record Key(int Id, string Raw);

    private sealed record Sent(HttpStatusCode Status, string Raw, string[] Challenges)
    {
        public JsonNode Body => JsonNode.Parse(Raw)!;
    }

    private async Task<Sent> SendAsync(ApiCall call)
    {
        using var response = await _fixture.Client.SendAsync(call.ToRequest());

        return new Sent(response.StatusCode, await response.Content.ReadAsStringAsync(), Challenges(response.Headers.WwwAuthenticate));
    }

    private async Task<Key> CreateKeyAsync()
    {
        var created = await SendAsync(new ApiCall(HttpMethod.Post, CanonicalPath) { Jwt = _fixture.Credentials.Jwt, Body = new JsonObject { ["purpose"] = $"bearer e2e {Guid.NewGuid():N}" } });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return new Key(created.Body["data"]!["id"]!.GetValue<int>(), created.Body["data"]!["apiKey"]!.GetValue<string>());
    }

    private async Task<string> KeyInStateAsync(RejectedKey rejected)
    {
        if (rejected == RejectedKey.Unknown) return ApiKeyMaterial.Generate();

        var key = await CreateKeyAsync();

        await _fixture.Run<IRepository>(repository => rejected == RejectedKey.Expired ? Expire(repository, key.Id) : Disable(repository, key.Id));

        return key.Raw;
    }

    private static Task Expire(IRepository repository, int id) => repository.ExecuteUpdateAsync<UserAccountApiKey>(k => k.Id == id, s => s.SetProperty(k => k.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));

    private static Task Disable(IRepository repository, int id) => repository.ExecuteUpdateAsync<UserAccountApiKey>(k => k.Id == id, s => s.SetProperty(k => k.IsDisabled, true));

    private static int[] KeyIds(Sent listed) => listed.Body["data"]!["items"]!.AsArray().Select(k => k!["id"]!.GetValue<int>()).Order().ToArray();

    private static JsonNode Listed(Sent listed, int id) => listed.Body["data"]!["items"]!.AsArray().Single(k => k!["id"]!.GetValue<int>() == id);

    private static string[] Challenges(HttpHeaderValueCollection<AuthenticationHeaderValue> headers) => headers.Select(h => h.ToString()).ToArray();
}
