using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.IdentityModel.Tokens;
using Squid.Api.Authentication.ApiKey;
using Squid.Api.Authentication.AssistantRunner;
using Squid.Api.Authentication.EnrollmentTicket;
using Squid.Api.Authentication.UploadTicket;
using Squid.Api.Authentication.UserSession;
using Squid.Core.Settings.Authentication;
using Squid.Message.Constants;

namespace Squid.Api.Extensions;

public static class AuthenticationExtension
{
    public static void AddCustomAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        var jwtKey = new JwtSymmetricKeySetting(configuration).Value;

        if (string.IsNullOrEmpty(jwtKey)) return;

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    AuthenticationType = AuthenticationSchemeConstants.JwtSessionAuthenticationType,
                    ValidateLifetime = true,
                    ValidateAudience = false,
                    ValidateIssuer = false,
                    ValidateIssuerSigningKey = true,
                    ClockSkew = TimeSpan.FromMinutes(5),
                    IssuerSigningKey = new SymmetricSecurityKey(
                        Encoding.UTF8.GetBytes(jwtKey.PadRight(256 / 8, '\0')))
                };
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = BearerApiKey.LeaveApiKeysToTheApiKeyScheme,
                    OnTokenValidated = UserSessionEvents.RejectEndedSignInAsync,
                    OnChallenge = UserSessionEvents.WriteSessionFailureChallengeAsync
                };
            })
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
                AuthenticationSchemeConstants.ApiKeyAuthenticationScheme, _ => { })
            .AddScheme<AuthenticationSchemeOptions, PackageUploadTicketAuthenticationHandler>(AuthenticationSchemeConstants.PackageUploadTicketScheme, _ => { })
            .AddScheme<AuthenticationSchemeOptions, TargetEnrollmentTicketAuthenticationHandler>(AuthenticationSchemeConstants.TargetEnrollmentTicketScheme, _ => { })
            .AddScheme<AuthenticationSchemeOptions, AssistantRunnerTokenAuthenticationHandler>(AuthenticationSchemeConstants.AssistantRunnerTokenScheme, _ => { })
            .AddScheme<AuthenticationSchemeOptions, AssistantRunTokenAuthenticationHandler>(AuthenticationSchemeConstants.AssistantRunTokenScheme, _ => { });

        services.AddAuthorization(options =>
        {
            var authenticatedUser = new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme, AuthenticationSchemeConstants.ApiKeyAuthenticationScheme).RequireAuthenticatedUser().Build();

            options.DefaultPolicy = authenticatedUser;
            options.FallbackPolicy = authenticatedUser;
        });

        services.AddSingleton<IAuthorizationMiddlewareResultHandler, ChallengeOnceAuthorizationResultHandler>();
    }

    /// <summary>
    /// Stops multi-scheme authorization challenge iteration once an earlier scheme (such as JwtBearer's structured
    /// 2FA/session-revoked JSON challenge) has already started the HTTP response, preventing later schemes from
    /// throwing when setting <c>Response.StatusCode</c> on a started Kestrel response.
    /// </summary>
    private sealed class ChallengeOnceAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
    {
        private readonly AuthorizationMiddlewareResultHandler _fallback = new();

        public async Task HandleAsync(
            RequestDelegate next,
            HttpContext context,
            AuthorizationPolicy policy,
            PolicyAuthorizationResult authorizeResult)
        {
            if (authorizeResult.Challenged && policy.AuthenticationSchemes.Count > 1)
            {
                foreach (var scheme in policy.AuthenticationSchemes)
                {
                    if (context.Response.HasStarted
                        || context.Items.ContainsKey(UserSessionEvents.JwtSessionChallengeHandledItemKey))
                    {
                        break;
                    }

                    await context.ChallengeAsync(scheme).ConfigureAwait(false);
                }

                return;
            }

            await _fallback.HandleAsync(next, context, policy, authorizeResult).ConfigureAwait(false);
        }
    }
}
