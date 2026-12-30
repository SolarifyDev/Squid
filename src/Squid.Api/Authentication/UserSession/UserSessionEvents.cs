using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Message.Constants;
using Squid.Message.Response;

namespace Squid.Api.Authentication.UserSession;

/// <summary>Ends a sign-in before its token expires: one made before the account was disabled, before its password/MFA changed, or missing required two-factor authentication is refused on its next request.</summary>
public static class UserSessionEvents
{
    internal const string JwtSessionValidationItemKey = "Squid.JwtSessionValidationFailure";
    internal const string JwtSessionChallengeHandledItemKey = "Squid.JwtSessionChallengeHandled";

    private static readonly JsonSerializerOptions ChallengeJsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task RejectEndedSignInAsync(TokenValidatedContext context)
    {
        var jwtValidator = context.HttpContext.RequestServices.GetService<IJwtSessionValidator>();
        if (jwtValidator != null)
        {
            var result = await jwtValidator.ValidateAsync(context.Principal, context.HttpContext.RequestAborted).ConfigureAwait(false);
            if (!result.IsValid)
            {
                context.HttpContext.Items[JwtSessionValidationItemKey] = result;
                context.Fail(result.Message ?? "The sign-in has ended");
            }

            return;
        }

        var sessions = context.HttpContext.RequestServices.GetRequiredService<IUserSessionValidator>();
        var userId = NumberOf(context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier));
        var signInVersion = NumberOf(context.Principal?.FindFirstValue(SquidClaimTypes.SignInVersion) ?? "0");

        if (userId != null && signInVersion != null && await sessions.IsActiveAsync(userId.Value, signInVersion.Value, context.HttpContext.RequestAborted).ConfigureAwait(false)) return;

        Log.Information("Sign-in of user {UserId} rejected: the account is disabled or no longer exists, or its password has changed since", userId);

        context.Fail("The sign-in has ended");
    }

    public static async Task WriteSessionFailureChallengeAsync(JwtBearerChallengeContext context)
    {
        if (!context.HttpContext.Items.TryGetValue(JwtSessionValidationItemKey, out var value)
            || value is not JwtSessionValidationResult failed
            || failed.IsValid
            || context.Response.HasStarted
            || context.HttpContext.Items.ContainsKey(JwtSessionChallengeHandledItemKey)
            || context.HttpContext.User?.Identity?.IsAuthenticated == true)
        {
            return;
        }

        context.HttpContext.Items[JwtSessionChallengeHandledItemKey] = true;
        context.HandleResponse();
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = BuildWwwAuthenticateHeader(failed);
        context.Response.ContentType = "application/json; charset=utf-8";

        var payload = JsonSerializer.Serialize(new SquidResponse
        {
            Code = HttpStatusCode.Unauthorized,
            Msg = failed.Message,
            ErrorKind = failed.ErrorKind
        }, ChallengeJsonOptions);

        await context.Response.WriteAsync(payload, context.HttpContext.RequestAborted).ConfigureAwait(false);
    }

    internal static string BuildWwwAuthenticateHeader(JwtSessionValidationResult failed) => failed.ErrorKind switch
    {
        TwoFactorErrorKinds.TwoFactorRequired =>
            $"{JwtBearerDefaults.AuthenticationScheme} error=\"insufficient_user_authentication\", error_description=\"Two-factor authentication is required\"",
        TwoFactorErrorKinds.SessionRevoked =>
            $"{JwtBearerDefaults.AuthenticationScheme} error=\"invalid_token\", error_description=\"Your session is no longer valid\"",
        _ => JwtBearerDefaults.AuthenticationScheme
    };

    private static int? NumberOf(string claim) => int.TryParse(claim, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
}
