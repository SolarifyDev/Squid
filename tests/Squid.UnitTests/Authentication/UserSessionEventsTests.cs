using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Squid.Api.Authentication.UserSession;
using Squid.Core.Services.Authentication;

namespace Squid.UnitTests.Authentication;

public class UserSessionEventsTests
{
    private const int Active = 5;
    private const int Unreadable = 7;

    [Theory]
    [InlineData("5", true)]
    [InlineData("6", false)]    // an account that is not active
    [InlineData("", false)]
    [InlineData("five", false)]
    [InlineData(null, false)]   // a token that names no account
    public async Task ATokenIsKept_OnlyForAnActiveAccount(string userId, bool kept)
    {
        var context = TokenOf(userId);

        await UserSessionEvents.RejectInactiveAccountAsync(context);

        (context.Result?.Failure == null).ShouldBe(kept);
    }

    [Fact]
    public async Task ALookupThatFails_IsAServerError_NeverASignOut()
    {
        var context = TokenOf(Unreadable.ToString());

        await Should.ThrowAsync<TimeoutException>(() => UserSessionEvents.RejectInactiveAccountAsync(context));

        context.Result.ShouldBeNull("a 401 makes the web app sign the person out, so a database problem must not look like one");
    }

    private static TokenValidatedContext TokenOf(string userId)
    {
        var sessions = new Mock<IUserSessionValidator>();

        sessions.Setup(s => s.IsActiveAsync(Active, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        sessions.Setup(s => s.IsActiveAsync(Unreadable, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());

        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton(sessions.Object).BuildServiceProvider() };
        var identity = new ClaimsIdentity(userId == null ? [] : [new Claim(ClaimTypes.NameIdentifier, userId)], JwtBearerDefaults.AuthenticationScheme);
        var scheme = new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler));

        return new TokenValidatedContext(http, scheme, new JwtBearerOptions()) { Principal = new ClaimsPrincipal(identity) };
    }
}
