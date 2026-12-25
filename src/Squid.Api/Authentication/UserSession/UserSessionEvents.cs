using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Squid.Core.Services.Authentication;

namespace Squid.Api.Authentication.UserSession;

/// <summary>Ends a sign-in with its account: a token issued before the account was disabled is refused on its next request, as the account's API keys are, not when it expires.</summary>
public static class UserSessionEvents
{
    public static async Task RejectInactiveAccountAsync(TokenValidatedContext context)
    {
        var sessions = context.HttpContext.RequestServices.GetRequiredService<IUserSessionValidator>();
        var userId = UserIdOf(context.Principal);

        if (userId != null && await sessions.IsActiveAsync(userId.Value, context.HttpContext.RequestAborted).ConfigureAwait(false)) return;

        Log.Information("Sign-in of user {UserId} rejected: the account is disabled or no longer exists", userId);

        context.Fail("The account is not active");
    }

    private static int? UserIdOf(ClaimsPrincipal principal) => int.TryParse(principal?.FindFirstValue(ClaimTypes.NameIdentifier), NumberStyles.None, CultureInfo.InvariantCulture, out var userId) ? userId : null;
}
