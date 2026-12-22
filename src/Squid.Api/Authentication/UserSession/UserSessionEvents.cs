using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Squid.Core.Services.Authentication;
using Squid.Message.Constants;

namespace Squid.Api.Authentication.UserSession;

/// <summary>Ends a sign-in before its token expires: one made before the account was disabled, or before its password was changed or reset, is refused on its next request.</summary>
public static class UserSessionEvents
{
    public static async Task RejectEndedSignInAsync(TokenValidatedContext context)
    {
        var sessions = context.HttpContext.RequestServices.GetRequiredService<IUserSessionValidator>();
        var userId = NumberOf(context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier));
        var signInVersion = NumberOf(context.Principal?.FindFirstValue(SquidClaimTypes.SignInVersion) ?? "0");

        if (userId != null && signInVersion != null && await sessions.IsActiveAsync(userId.Value, signInVersion.Value, context.HttpContext.RequestAborted).ConfigureAwait(false)) return;

        Log.Information("Sign-in of user {UserId} rejected: the account is disabled or no longer exists, or its password has changed since", userId);

        context.Fail("The sign-in has ended");
    }

    private static int? NumberOf(string claim) => int.TryParse(claim, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
}
