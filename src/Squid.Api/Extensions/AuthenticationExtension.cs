using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;
using Squid.Api.Authentication.ApiKey;
using Squid.Core.Services.Account;
using Squid.Core.Services.Caching;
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
                        context.Response.Headers[HeaderNames.WWWAuthenticate] = JwtBearerDefaults.AuthenticationScheme;

                        var response = new SquidResponse
                        {
                            Code = HttpStatusCode.Unauthorized,
                            Msg = "Unauthorized"
                        };

                        await context.Response.WriteAsync(JsonSerializer.Serialize(response, ResponseJsonOptions)).ConfigureAwait(false);
                    }
                };
            })
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandlerWithoutChallenge>(
                AuthenticationSchemeConstants.ApiKeyAuthenticationScheme, _ => { });

        services.AddAuthorization(options =>
        {
            options.DefaultPolicy = new AuthorizationPolicyBuilder(
                JwtBearerDefaults.AuthenticationScheme,
                AuthenticationSchemeConstants.ApiKeyAuthenticationScheme).RequireAuthenticatedUser().Build();
            options.FallbackPolicy = new AuthorizationPolicyBuilder(
                JwtBearerDefaults.AuthenticationScheme,
                AuthenticationSchemeConstants.ApiKeyAuthenticationScheme)
                .RequireAuthenticatedUser().Build();
        });
    }

    private sealed class ApiKeyAuthenticationHandlerWithoutChallenge : ApiKeyAuthenticationHandler
    {
        public ApiKeyAuthenticationHandlerWithoutChallenge(
            IOptionsMonitor<ApiKeyAuthenticationOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder,
            IAccountService accountService,
            ICacheManager cacheManager)
            : base(options, logger, encoder, accountService, cacheManager)
        {
        }

        protected override Task HandleChallengeAsync(AuthenticationProperties properties) => Task.CompletedTask;
    }
}
