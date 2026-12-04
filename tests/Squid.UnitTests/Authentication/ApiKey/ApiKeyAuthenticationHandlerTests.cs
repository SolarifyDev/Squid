using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Shouldly;
using Squid.Api.Authentication.ApiKey;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Account;
using Xunit;

namespace Squid.UnitTests.Authentication.ApiKey;

/// <summary>
/// The handler only reads the <c>X-API-KEY</c> header (or, when that is absent, an API key sent as a bearer token), turns the key identity that <see cref="IApiKeyAuthenticationService"/> resolves into a
/// principal, and says on the challenge why a presented key was rejected. The cache, disabled-owner, expiry and last-used rules live in that
/// service and are pinned by <c>ApiKeyAuthenticationServiceTests</c>.
/// </summary>
public sealed class ApiKeyAuthenticationHandlerTests
{
    private static readonly ApiKeyIdentityDto Alice = new() { KeyId = 31, KeyHint = "API-H0G4", User = new UserAccountDto { Id = 7, UserName = "alice" } };

    [Fact]
    public async Task Authenticate_ResolvedKey_Succeeds_WithOwnerAndKeyIdClaims()
    {
        var (handler, _) = MakeHandler(Authenticated(Alice));

        await handler.InitializeAsync(NewScheme(), NewHttpContextWithApiKey("real-key"));
        var result = await handler.AuthenticateAsync();

        result.Succeeded.ShouldBeTrue();
        result.Principal.Identity.IsAuthenticated.ShouldBeTrue();
        result.Principal.Identity.AuthenticationType.ShouldBe(AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);
        result.Principal.FindFirstValue(ClaimTypes.NameIdentifier).ShouldBe("7");
        result.Principal.FindFirstValue(ClaimTypes.Name).ShouldBe("alice");
        result.Principal.FindFirstValue(SquidClaimTypes.ApiKeyId).ShouldBe("31");
    }

    [Theory]
    [InlineData(ApiKeyKind.User, "User")]
    [InlineData(ApiKeyKind.Bootstrap, "Bootstrap")]
    [InlineData(ApiKeyKind.AiAgent, "AiAgent")]
    public async Task Authenticate_ResolvedKey_CarriesItsKindAsAClaim(ApiKeyKind kind, string expectedClaim)
    {
        var (handler, _) = MakeHandler(Authenticated(new ApiKeyIdentityDto { KeyId = 31, KeyHint = "API-H0G4", Kind = kind, User = Alice.User }));

        await handler.InitializeAsync(NewScheme(), NewHttpContextWithApiKey("real-key"));
        var result = await handler.AuthenticateAsync();

        result.Principal.FindFirstValue(SquidClaimTypes.ApiKeyKind).ShouldBe(expectedClaim);
    }

    [Fact]
    public void ApiKeyKindClaimType_IsPinned()
    {
        // Read back by the caller-origin accessor; renaming it silently turns every AI-agent key into an ordinary one.
        SquidClaimTypes.ApiKeyKind.ShouldBe("squid:api_key_kind");
    }

    [Fact]
    public async Task Authenticate_PassesThePresentedKeyToTheService()
    {
        var (handler, apiKeys) = MakeHandler(Authenticated(Alice));

        await handler.InitializeAsync(NewScheme(), NewHttpContextWithApiKey("real-key"));
        await handler.AuthenticateAsync();

        apiKeys.Verify(s => s.AuthenticateKeyAsync("real-key", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(ApiKeyAuthenticationOutcome.Expired)]
    [InlineData(ApiKeyAuthenticationOutcome.Rejected)]
    public async Task Authenticate_RejectedKey_FailsWithTheOutcome(ApiKeyAuthenticationOutcome outcome)
    {
        var (handler, _) = MakeHandler(new ApiKeyAuthenticationResultDto { Outcome = outcome });

        await handler.InitializeAsync(NewScheme(), NewHttpContextWithApiKey("real-key"));
        var result = await handler.AuthenticateAsync();

        result.Succeeded.ShouldBeFalse();
        result.None.ShouldBeFalse();
        result.Failure.ShouldBeOfType<ApiKeyRejectedException>().Outcome.ShouldBe(outcome);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task Authenticate_NoApiKey_NoResult(string header)
    {
        var (handler, apiKeys) = MakeHandler(Authenticated(Alice));

        await handler.InitializeAsync(NewScheme(), header == null ? new DefaultHttpContext() : NewHttpContextWithApiKey(header));
        var result = await handler.AuthenticateAsync();

        result.None.ShouldBeTrue();
        apiKeys.Verify(s => s.AuthenticateKeyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(ApiKeyAuthenticationOutcome.Expired, "ApiKey error=\"invalid_token\", error_description=\"The API key has expired\"")]
    [InlineData(ApiKeyAuthenticationOutcome.Rejected, "ApiKey error=\"invalid_token\", error_description=\"The API key is not valid\"")]
    public async Task Challenge_RejectedKey_SaysWhyInWwwAuthenticate(ApiKeyAuthenticationOutcome outcome, string expectedHeader)
    {
        var (handler, _) = MakeHandler(new ApiKeyAuthenticationResultDto { Outcome = outcome });
        var context = NewHttpContextWithApiKey("real-key");

        await handler.InitializeAsync(NewScheme(), context);
        await handler.AuthenticateAsync();
        await handler.ChallengeAsync(new AuthenticationProperties());

        context.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);
        context.Response.Headers[HeaderNames.WWWAuthenticate].ToString().ShouldBe(expectedHeader);
    }

    [Fact]
    public async Task Challenge_NoApiKey_AddsNoHeader()
    {
        var (handler, _) = MakeHandler(Authenticated(Alice));
        var context = new DefaultHttpContext();

        await handler.InitializeAsync(NewScheme(), context);
        await handler.ChallengeAsync(new AuthenticationProperties());

        context.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);
        context.Response.Headers.ContainsKey(HeaderNames.WWWAuthenticate).ShouldBeFalse();
    }

    [Fact]
    public async Task Challenge_ServiceFailure_AddsNoHeader()
    {
        // An unexpected failure (cache or database down) must not surface its message to the caller.
        var (handler, apiKeys) = MakeHandler(Authenticated(Alice));
        apiKeys.Setup(s => s.AuthenticateKeyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("redis down at 10.0.0.5"));
        var context = NewHttpContextWithApiKey("real-key");

        await handler.InitializeAsync(NewScheme(), context);
        await handler.ChallengeAsync(new AuthenticationProperties());

        context.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);
        context.Response.Headers.ContainsKey(HeaderNames.WWWAuthenticate).ShouldBeFalse();
    }

    // ── Bearer ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Authenticate_KeySentAsBearer_Succeeds_WithTheSameClaims()
    {
        var bearerKey = ApiKeyMaterial.Generate();
        var (handler, apiKeys) = MakeHandler(Authenticated(new ApiKeyIdentityDto { KeyId = 31, KeyHint = "API-H0G4", Kind = ApiKeyKind.AiAgent, User = Alice.User }));

        await handler.InitializeAsync(NewScheme(), NewHttpContext(apiKey: null, authorization: $"Bearer {bearerKey}"));
        var result = await handler.AuthenticateAsync();

        result.Succeeded.ShouldBeTrue();
        result.Principal.Identity.AuthenticationType.ShouldBe(AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);
        result.Principal.FindFirstValue(ClaimTypes.NameIdentifier).ShouldBe("7");
        result.Principal.FindFirstValue(SquidClaimTypes.ApiKeyId).ShouldBe("31");
        result.Principal.FindFirstValue(SquidClaimTypes.ApiKeyKind).ShouldBe("AiAgent");
        apiKeys.Verify(s => s.AuthenticateKeyAsync(bearerKey, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("real-key")]   // any X-API-KEY, even one that is not in the current format
    [InlineData(null)]         // generated: a second, different key in the current format
    public async Task Authenticate_BothHeaders_TheXApiKeyWins_AndTheBearerKeyIsNeverLookedUp(string header)
    {
        var headerKey = header ?? ApiKeyMaterial.Generate();
        var bearerKey = ApiKeyMaterial.Generate();
        var (handler, apiKeys) = MakeHandler(Authenticated(Alice));

        await handler.InitializeAsync(NewScheme(), NewHttpContext(headerKey, $"Bearer {bearerKey}"));
        await handler.AuthenticateAsync();

        apiKeys.Verify(s => s.AuthenticateKeyAsync(headerKey, It.IsAny<CancellationToken>()), Times.Once);
        apiKeys.Verify(s => s.AuthenticateKeyAsync(bearerKey, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Authenticate_RejectedXApiKey_WithAValidBearerKey_StillFails_AsItDidBefore()
    {
        var (handler, apiKeys) = MakeHandler(Authenticated(Alice));
        apiKeys.Setup(s => s.AuthenticateKeyAsync("rejected-key", It.IsAny<CancellationToken>())).ReturnsAsync(new ApiKeyAuthenticationResultDto { Outcome = ApiKeyAuthenticationOutcome.Rejected });

        await handler.InitializeAsync(NewScheme(), NewHttpContext("rejected-key", $"Bearer {ApiKeyMaterial.Generate()}"));
        var result = await handler.AuthenticateAsync();

        result.Failure.ShouldBeOfType<ApiKeyRejectedException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Authenticate_BlankXApiKey_FallsBackToTheBearerKey(string header)
    {
        var bearerKey = ApiKeyMaterial.Generate();
        var (handler, apiKeys) = MakeHandler(Authenticated(Alice));

        await handler.InitializeAsync(NewScheme(), NewHttpContext(header, $"Bearer {bearerKey}"));
        var result = await handler.AuthenticateAsync();

        result.Succeeded.ShouldBeTrue();
        apiKeys.Verify(s => s.AuthenticateKeyAsync(bearerKey, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("Bearer header.payload.signature")]   // a JWT stays JwtBearer's
    [InlineData("Bearer API-SHORT")]                  // not the current format
    [InlineData("Basic dXNlcjpwYXNz")]
    public async Task Authenticate_BearerThatIsNotAnApiKey_NoResult_AndNothingIsLookedUp(string authorization)
    {
        var (handler, apiKeys) = MakeHandler(Authenticated(Alice));

        await handler.InitializeAsync(NewScheme(), NewHttpContext(apiKey: null, authorization));
        var result = await handler.AuthenticateAsync();

        result.None.ShouldBeTrue();
        apiKeys.Verify(s => s.AuthenticateKeyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(ApiKeyAuthenticationOutcome.Expired, "ApiKey error=\"invalid_token\", error_description=\"The API key has expired\"")]
    [InlineData(ApiKeyAuthenticationOutcome.Rejected, "ApiKey error=\"invalid_token\", error_description=\"The API key is not valid\"")]
    public async Task Challenge_RejectedBearerKey_SaysWhy_ExactlyAsForTheHeader(ApiKeyAuthenticationOutcome outcome, string expectedHeader)
    {
        var (handler, _) = MakeHandler(new ApiKeyAuthenticationResultDto { Outcome = outcome });
        var context = NewHttpContext(apiKey: null, $"Bearer {ApiKeyMaterial.Generate()}");

        await handler.InitializeAsync(NewScheme(), context);
        await handler.ChallengeAsync(new AuthenticationProperties());

        context.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);
        context.Response.Headers[HeaderNames.WWWAuthenticate].ToString().ShouldBe(expectedHeader);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static ApiKeyAuthenticationResultDto Authenticated(ApiKeyIdentityDto identity) => new() { Outcome = ApiKeyAuthenticationOutcome.Authenticated, Identity = identity };

    private static (ApiKeyAuthenticationHandler Handler, Mock<IApiKeyAuthenticationService> ApiKeys) MakeHandler(ApiKeyAuthenticationResultDto result)
    {
        var optionsMonitor = new Mock<IOptionsMonitor<ApiKeyAuthenticationOptions>>();
        optionsMonitor.Setup(o => o.Get(It.IsAny<string>())).Returns(new ApiKeyAuthenticationOptions());

        var apiKeys = new Mock<IApiKeyAuthenticationService>();
        apiKeys.Setup(s => s.AuthenticateKeyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(result);

        var handler = new ApiKeyAuthenticationHandler(optionsMonitor.Object, new NullLoggerFactory(), UrlEncoder.Default, apiKeys.Object);

        return (handler, apiKeys);
    }

    private static AuthenticationScheme NewScheme()
        => new("ApiKey", null, typeof(ApiKeyAuthenticationHandler));

    private static HttpContext NewHttpContextWithApiKey(string apiKey)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers["X-API-KEY"] = apiKey;
        return ctx;
    }

    private static HttpContext NewHttpContext(string apiKey, string authorization)
    {
        var ctx = new DefaultHttpContext();

        if (apiKey != null) ctx.Request.Headers["X-API-KEY"] = apiKey;
        if (authorization != null) ctx.Request.Headers.Authorization = authorization;

        return ctx;
    }
}
