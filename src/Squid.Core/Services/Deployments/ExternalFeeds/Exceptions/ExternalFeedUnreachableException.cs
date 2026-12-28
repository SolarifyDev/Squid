using System.Net.Sockets;
using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Services.Deployments.ExternalFeeds.Exceptions;

/// <summary>The server of a feed could not be read. Says which host and what kind of failure in Squid's words; the library's own are in the inner exception.</summary>
public sealed class ExternalFeedUnreachableException(ExternalFeed feed, Exception inner) : InvalidOperationException($"The feed \"{feed.Name}\" could not be read: {HostOf(feed)} {Reason(inner)}.", inner)
{
    private static string HostOf(ExternalFeed feed) => Uri.TryCreate(feed.FeedUri?.Trim(), UriKind.Absolute, out var address) ? address.Authority : "its server";

    private static string Reason(Exception exception) => exception switch
    {
        OperationCanceledException => "did not answer in time",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "was not found (the name does not resolve)",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "could not be reached securely (check its certificate)",
        HttpRequestException { InnerException: SocketException { SocketErrorCode: SocketError.ConnectionRefused } } => "refused the connection",
        _ => "could not be reached"
    };
}
