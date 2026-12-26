namespace Squid.Api.LiveEvents;

public static class LiveStreamsExtension
{
    public static IServiceCollection AddSquidLiveStreams(this IServiceCollection services)
    {
        services.AddSingleton<LiveStreamAccess>();
        services.AddSingleton<LiveStreamPlaces>();

        return services.AddScoped<ILiveStreams, LiveStreams>();
    }
}
