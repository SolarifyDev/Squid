using Correlate;
using Squid.Core.Constants;
using Squid.Core.Services.Http;

namespace Squid.Api.Extensions;

public static class HttpClientExtension
{
    public static void AddHttpClientInternal(this IServiceCollection services)
    {
        services.AddHttpClient(string.Empty, (sp, c) =>
        {
            var correlationContextAccessor = sp.GetRequiredService<ICorrelationContextAccessor>();

            if (correlationContextAccessor.CorrelationContext == null) return;

            foreach (var correlationIdHeader in SquidApiConstants.CorrelationIdHeaders)
            {
                c.DefaultRequestHeaders.Add(correlationIdHeader, correlationContextAccessor.CorrelationContext.CorrelationId);
            }
        });

        // The model gets no correlation headers (it is a third party) and one long-lived handler: its connections are renewed by PooledConnectionLifetime, not by the factory.
        services.AddHttpClient(ModelHttpClient.Name).ConfigurePrimaryHttpMessageHandler(() => ModelHttpClient.CreateHandler()).SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        services.AddHttpClient(ExternalFeedHttpClient.Name).ConfigurePrimaryHttpMessageHandler(() => ExternalFeedHttpClient.CreateHandler(publicOnly: false)).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddHttpClient(ExternalFeedHttpClient.PublicOnlyName).ConfigurePrimaryHttpMessageHandler(() => ExternalFeedHttpClient.CreateHandler(publicOnly: true)).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
    }
}
