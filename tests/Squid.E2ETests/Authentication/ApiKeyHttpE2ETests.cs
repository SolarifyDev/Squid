using System.Net;
using Shouldly;
using Squid.Api.Authentication.ApiKey;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Authentication;

/// <summary>API key credentials remain valid while the routes that manage them are disabled.</summary>
[Trait("Category", "E2E")]
public class ApiKeyHttpE2ETests : IClassFixture<ApiHostE2EFixture<ApiKeyHttpE2ETests>>
{
    private const string ProtectedPath = "/api/v2/permissions";

    private readonly ApiHostE2EFixture<ApiKeyHttpE2ETests> _fixture;

    public ApiKeyHttpE2ETests(ApiHostE2EFixture<ApiKeyHttpE2ETests> fixture) => _fixture = fixture;

    [Fact]
    public async Task ExistingApiKey_StillAuthenticates()
    {
        using var response = await _fixture.Client.SendAsync(new ApiCall(HttpMethod.Get, ProtectedPath) { ApiKey = _fixture.Credentials.ApiKey }.ToRequest());

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task UnknownApiKey_IsRejectedWithTheExistingChallenge()
    {
        using var response = await _fixture.Client.SendAsync(new ApiCall(HttpMethod.Get, ProtectedPath) { ApiKey = _fixture.Credentials.UnknownApiKey }.ToRequest());

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Select(h => h.ToString()).ShouldContain($"ApiKey error=\"invalid_token\", error_description=\"{ApiKeyChallenge.InvalidDescription}\"");
    }
}
