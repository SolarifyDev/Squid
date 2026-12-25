using Squid.Core.Settings.CorsPolicy;

namespace Squid.Api.Extensions;

public static class CorsPolicyExtension
{
    // A web UI on another origin has the browser ask for permission before each request. Without a lifetime that answer is forgotten after 5
    // seconds, which doubles nearly every call. Two hours is the most Chrome keeps.
    private static readonly TimeSpan PreflightLifetime = TimeSpan.FromHours(2);

    public static IServiceCollection AddCorsPolicy(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddCors(options =>
        {
            options.AddDefaultPolicy(
                policy =>
                {
                    policy.WithOrigins(new AllowableCorsOriginsSetting(configuration).Value)
                        .AllowAnyHeader()
                        .AllowAnyMethod()
                        .AllowCredentials()
                        .WithExposedHeaders("Retry-After")
                        .SetPreflightMaxAge(PreflightLifetime);
                });
        });
        return services;
    }
}