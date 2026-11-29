using System.Text.Encodings.Web;
using System.Threading;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Squid.Api.Authentication.ApiKey;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Message.Models.Account;
using Xunit;

namespace Squid.UnitTests.Authentication.ApiKey;

/// <summary>
/// The handler only reads the <c>X-API-KEY</c> header and turns the owner that <see cref="IApiKeyAuthenticationService"/> resolves into a principal.
/// The cache, disabled-owner, expiry and last-used rules live in that service and are pinned by <c>ApiKeyAuthenticationServiceTests</c>.
/// </summary>
public sealed class ApiKeyAuthenticationHandlerTests
{
    [Fact]
    public async Task Authenticate_ResolvedOwner_Succeeds()
    {
        var (handler, _) = MakeHandler(resolvedUser: new UserAccountDto { Id = 7, UserName = "alice" });

        await handler.InitializeAsync(NewScheme(), NewHttpContextWithApiKey("real-key"));
        var result = await handler.AuthenticateAsync();

        result.Succeeded.ShouldBeTrue();
        result.Principal.Identity.IsAuthenticated.ShouldBeTrue();
    }

    [Fact]
    public async Task Authenticate_PassesThePresentedKeyToTheService()
    {
        var (handler, apiKeys) = MakeHandler(resolvedUser: new UserAccountDto { Id = 7, UserName = "alice" });

        await handler.InitializeAsync(NewScheme(), NewHttpContextWithApiKey("real-key"));
        await handler.AuthenticateAsync();

        apiKeys.Verify(s => s.AuthenticateAsync("real-key", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Authenticate_UnresolvedKey_ReturnsNoResult()
    {
        // Unknown, disabled-owner and expired keys all come back as null from the service.
        var (handler, _) = MakeHandler(resolvedUser: null);

        await handler.InitializeAsync(NewScheme(), NewHttpContextWithApiKey("real-key"));
        var result = await handler.AuthenticateAsync();

        result.Succeeded.ShouldBeFalse();
        result.None.ShouldBeTrue();
    }

    [Fact]
    public async Task Authenticate_NoApiKey_NoResult()
    {
        var (handler, apiKeys) = MakeHandler(resolvedUser: null);

        await handler.InitializeAsync(NewScheme(), NewHttpContextWithoutApiKey());
        var result = await handler.AuthenticateAsync();

        result.None.ShouldBeTrue();
        apiKeys.Verify(s => s.AuthenticateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static (ApiKeyAuthenticationHandler Handler, Mock<IApiKeyAuthenticationService> ApiKeys) MakeHandler(UserAccountDto resolvedUser)
    {
        var optionsMonitor = new Mock<IOptionsMonitor<ApiKeyAuthenticationOptions>>();
        optionsMonitor.Setup(o => o.Get(It.IsAny<string>())).Returns(new ApiKeyAuthenticationOptions());

        var apiKeys = new Mock<IApiKeyAuthenticationService>();
        apiKeys.Setup(s => s.AuthenticateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(resolvedUser);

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

    private static HttpContext NewHttpContextWithoutApiKey()
    {
        return new DefaultHttpContext();
    }
}
