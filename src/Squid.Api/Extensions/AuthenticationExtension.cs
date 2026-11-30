using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;
using Squid.Api.Authentication.ApiKey;
using Squid.Core.Settings.Authentication;
using Squid.Message.Constants;
using Squid.Message.Response;

namespace Squid.Api.Extensions;

public static class AuthenticationExtension
{
    private static readonly JsonSerializerOptions ResponseJsonOptions = new(JsonSerializerDefaults.Web);

    public static void AddCustomAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        var jwtKey = new JwtSymmetricKeySetting(configuration).Value;

        if (string.IsNullOrEmpty(jwtKey)) return;

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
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
                    OnChallenge = async context =>
                    {
                        context.HandleResponse();

                        if (context.Response.HasStarted) return;

                        context.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                        context.Response.ContentType = "application/json";
                        context.Response.Headers.Append(HeaderNames.WWWAuthenticate, JwtBearerDefaults.AuthenticationScheme);

                        var response = new SquidResponse
                        {
                            Code = HttpStatusCode.Unauthorized,
                            Msg = "Unauthorized"
                        };

                        await context.Response.WriteAsync(JsonSerializer.Serialize(response, ResponseJsonOptions)).ConfigureAwait(false);
                    }
                };
            })
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
                AuthenticationSchemeConstants.ApiKeyAuthenticationScheme, _ => { });

        services.AddSingleton<IAuthorizationMiddlewareResultHandler, ApiFirstChallengeAuthorizationMiddlewareResultHandler>();

        services.AddAuthorization(options =>
        {
            var authenticatedUser = new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme, AuthenticationSchemeConstants.ApiKeyAuthenticationScheme).RequireAuthenticatedUser().Build();

            options.DefaultPolicy = authenticatedUser;
            options.FallbackPolicy = authenticatedUser;
        });
    }
}

/// <summary>
/// Authentication still runs JWT before API key so a valid API key wins the actor/provenance identity. When authorization challenges, issue the
/// API-key reason first and only then let JWT write the shared 401 envelope, so neither challenge overwrites the other.
/// </summary>
public sealed class ApiFirstChallengeAuthorizationMiddlewareResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _defaultHandler = new();

    public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Challenged)
        {
            var schemes = policy.AuthenticationSchemes.OrderBy(scheme => scheme == AuthenticationSchemeConstants.ApiKeyAuthenticationScheme ? 0 : 1);

            return ChallengeInOrderAsync(context, schemes);
        }

        return _defaultHandler.HandleAsync(next, context, policy, authorizeResult);
    }

    private static async Task ChallengeInOrderAsync(HttpContext context, IEnumerable<string> schemes)
    {
        foreach (var scheme in schemes)
            await context.ChallengeAsync(scheme).ConfigureAwait(false);
    }
}
