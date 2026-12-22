using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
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
                options.Events = new JwtBearerEvents { OnMessageReceived = BearerApiKey.LeaveApiKeysToTheApiKeyScheme, OnTokenValidated = UserSessionEvents.RejectInactiveAccountAsync };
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
    }
}
