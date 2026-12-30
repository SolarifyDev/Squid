using System.IO;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Squid.Api.Authentication.UserSession;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Message.Constants;

namespace Squid.UnitTests.Authentication;

public class UserSessionEventsTests
{
    private const int Active = 5;
    private const int NeverChanged = 6;
    private const int Unreadable = 7;
    private const int CurrentVersion = 3;

    [Theory]
    [InlineData("5", true)]
    [InlineData("8", false)]    // an account that is not active
    [InlineData("", false)]
    [InlineData("five", false)]
    [InlineData(null, false)]   // a token that names no account
    public async Task ATokenIsKept_OnlyForAnActiveAccount(string userId, bool kept)
    {
        var context = TokenOf(userId);

        await UserSessionEvents.RejectEndedSignInAsync(context);

        (context.Result?.Failure == null).ShouldBe(kept);
    }

    [Theory]
    [InlineData(Active, "3", true)]
    [InlineData(Active, "2", false)]           // from before the last password change
    [InlineData(Active, null, false)]          // from before the upgrade, and the password has changed since
    [InlineData(NeverChanged, null, true)]     // from before the upgrade
    [InlineData(Active, "three", false)]
    public async Task ATokenIsKept_OnlyWithTheAccountsCurrentVersion_AndATokenThatNamesNoneHasVersionZero(int userId, string version, bool kept)
    {
        var context = TokenOf(userId.ToString(), version);

        await UserSessionEvents.RejectEndedSignInAsync(context);

        (context.Result?.Failure == null).ShouldBe(kept);
    }

    [Fact]
    public async Task ALookupThatFails_IsAServerError_NeverASignOut()
    {
        var context = TokenOf(Unreadable.ToString());

        await Should.ThrowAsync<TimeoutException>(() => UserSessionEvents.RejectEndedSignInAsync(context));

        context.Result.ShouldBeNull("a 401 makes the web app sign the person out, so a database problem must not look like one");
    }

    [Fact]
    public async Task WriteSessionFailureChallenge_Writes401WithBearerHeaderAndStructuredErrorKind()
    {
        var jwtValidator = new Mock<IJwtSessionValidator>();
        jwtValidator
            .Setup(v => v.ValidateAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(JwtSessionValidationResult.Failed(TwoFactorErrorKinds.TwoFactorRequired, "2FA needed"));

        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(jwtValidator.Object).BuildServiceProvider()
        };
        http.Response.Body = new MemoryStream();

        var scheme = new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler));
        var validated = new TokenValidatedContext(http, scheme, new JwtBearerOptions()) { Principal = new ClaimsPrincipal(new ClaimsIdentity()) };
        await UserSessionEvents.RejectEndedSignInAsync(validated);

        var challenge = new JwtBearerChallengeContext(http, scheme, new JwtBearerOptions(), new AuthenticationProperties());
        await UserSessionEvents.WriteSessionFailureChallengeAsync(challenge);

        challenge.Handled.ShouldBeTrue();
        http.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);
        http.Response.Headers.WWWAuthenticate.ToString().ShouldBe(
            "Bearer error=\"insufficient_user_authentication\", error_description=\"Two-factor authentication is required\"");
        http.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(http.Response.Body);
        doc.RootElement.GetProperty("errorKind").GetString().ShouldBe(TwoFactorErrorKinds.TwoFactorRequired);
        doc.RootElement.GetProperty("msg").GetString().ShouldBe("2FA needed");
    }

    [Fact]
    public async Task WriteSessionFailureChallenge_ForSessionRevoked_SetsRfc6750InvalidTokenHeader()
    {
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();
        http.Items[UserSessionEvents.JwtSessionValidationItemKey] = JwtSessionValidationResult.Failed(TwoFactorErrorKinds.SessionRevoked, "revoked");

        var scheme = new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler));
        var challenge = new JwtBearerChallengeContext(http, scheme, new JwtBearerOptions(), new AuthenticationProperties());
        await UserSessionEvents.WriteSessionFailureChallengeAsync(challenge);

        challenge.Handled.ShouldBeTrue();
        http.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);
        http.Response.Headers.WWWAuthenticate.ToString().ShouldBe(
            "Bearer error=\"invalid_token\", error_description=\"Your session is no longer valid\"");
    }

    [Fact]
    public async Task WriteSessionFailureChallenge_WhenAlreadyAuthenticatedByAnotherScheme_DoesNothing()
    {
        var jwtValidator = new Mock<IJwtSessionValidator>();
        jwtValidator
            .Setup(v => v.ValidateAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(JwtSessionValidationResult.Failed(TwoFactorErrorKinds.SessionRevoked, "revoked"));

        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(jwtValidator.Object).BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "5")], "ApiKey"))
        };
        http.Response.Body = new MemoryStream();

        var scheme = new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler));
        var validated = new TokenValidatedContext(http, scheme, new JwtBearerOptions()) { Principal = new ClaimsPrincipal(new ClaimsIdentity()) };
        await UserSessionEvents.RejectEndedSignInAsync(validated);

        var challenge = new JwtBearerChallengeContext(http, scheme, new JwtBearerOptions(), new AuthenticationProperties());
        await UserSessionEvents.WriteSessionFailureChallengeAsync(challenge);

        challenge.Handled.ShouldBeFalse();
        http.Response.Body.Length.ShouldBe(0);
    }

    [Fact]
    public async Task RejectEndedSignIn_WithJwtSessionValidator_ValidAndFailureAndExceptionPropagation()
    {
        var validValidator = new Mock<IJwtSessionValidator>();
        validValidator
            .Setup(v => v.ValidateAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(JwtSessionValidationResult.Valid);

        var scheme = new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler));
        var validHttp = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton(validValidator.Object).BuildServiceProvider() };
        var validCtx = new TokenValidatedContext(validHttp, scheme, new JwtBearerOptions()) { Principal = new ClaimsPrincipal(new ClaimsIdentity()) };

        await UserSessionEvents.RejectEndedSignInAsync(validCtx);
        validCtx.Result.ShouldBeNull();
        validHttp.Items.ContainsKey(UserSessionEvents.JwtSessionValidationItemKey).ShouldBeFalse();

        // DB failure through production IJwtSessionValidator must propagate as server error, never a 401 sign-out.
        var failingValidator = new Mock<IJwtSessionValidator>();
        failingValidator
            .Setup(v => v.ValidateAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("db down"));

        var errorHttp = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton(failingValidator.Object).BuildServiceProvider() };
        var errorCtx = new TokenValidatedContext(errorHttp, scheme, new JwtBearerOptions()) { Principal = new ClaimsPrincipal(new ClaimsIdentity()) };

        await Should.ThrowAsync<TimeoutException>(() => UserSessionEvents.RejectEndedSignInAsync(errorCtx));
        errorCtx.Result.ShouldBeNull();
        errorHttp.Items.ContainsKey(UserSessionEvents.JwtSessionValidationItemKey).ShouldBeFalse();
    }

    [Fact]
    public async Task WriteSessionFailureChallenge_SetsHandledSentinelAndIgnoresDuplicateOrMissingFailure()
    {
        var scheme = new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler));

        // Without JwtSessionValidationItemKey (e.g. expired/malformed JWT): leave unhandled for default Bearer challenge.
        var plainHttp = new DefaultHttpContext();
        plainHttp.Response.Body = new MemoryStream();
        var plainChallenge = new JwtBearerChallengeContext(plainHttp, scheme, new JwtBearerOptions(), new AuthenticationProperties());
        await UserSessionEvents.WriteSessionFailureChallengeAsync(plainChallenge);
        plainChallenge.Handled.ShouldBeFalse();
        plainHttp.Items.ContainsKey(UserSessionEvents.JwtSessionChallengeHandledItemKey).ShouldBeFalse();

        // With failure item: writes once, sets sentinel, and ignores a duplicate challenge call.
        var failedHttp = new DefaultHttpContext();
        failedHttp.Response.Body = new MemoryStream();
        failedHttp.Items[UserSessionEvents.JwtSessionValidationItemKey] = JwtSessionValidationResult.Failed(TwoFactorErrorKinds.SessionRevoked, "revoked");

        var first = new JwtBearerChallengeContext(failedHttp, scheme, new JwtBearerOptions(), new AuthenticationProperties());
        await UserSessionEvents.WriteSessionFailureChallengeAsync(first);
        first.Handled.ShouldBeTrue();
        failedHttp.Items.ContainsKey(UserSessionEvents.JwtSessionChallengeHandledItemKey).ShouldBeTrue();
        var lengthAfterFirst = failedHttp.Response.Body.Length;

        var second = new JwtBearerChallengeContext(failedHttp, scheme, new JwtBearerOptions(), new AuthenticationProperties());
        await UserSessionEvents.WriteSessionFailureChallengeAsync(second);
        second.Handled.ShouldBeFalse();
        failedHttp.Response.Body.Length.ShouldBe(lengthAfterFirst);
    }

    private static TokenValidatedContext TokenOf(string userId, string version = "3")
    {
        var sessions = new Mock<IUserSessionValidator>();

        sessions.Setup(s => s.IsActiveAsync(Active, CurrentVersion, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        sessions.Setup(s => s.IsActiveAsync(NeverChanged, 0, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        sessions.Setup(s => s.IsActiveAsync(Unreadable, It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());

        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton(sessions.Object).BuildServiceProvider() };
        var identity = new ClaimsIdentity(JwtBearerDefaults.AuthenticationScheme);
        var scheme = new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler));

        if (userId != null) identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, userId));
        if (version != null) identity.AddClaim(new Claim(SquidClaimTypes.SignInVersion, version));

        return new TokenValidatedContext(http, scheme, new JwtBearerOptions()) { Principal = new ClaimsPrincipal(identity) };
    }
}
