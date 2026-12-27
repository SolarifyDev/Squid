using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ExternalFeeds.Exceptions;

namespace Squid.Core.Services.Deployments.ExternalFeeds;

/// <summary>Reads a feed for a person who waits for the answer: a server that cannot be reached is told in Squid's words.</summary>
internal static class ExternalFeedReading
{
    public static async Task<List<string>> ReadAsync(ExternalFeed feed, Func<Task<List<string>>> read, CancellationToken ct)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (IsUnreachable(ex, ct))
        {
            throw new ExternalFeedUnreachableException(feed, ex);
        }
    }

    // Not when it was the caller who stopped waiting.
    private static bool IsUnreachable(Exception exception, CancellationToken ct) => exception is HttpRequestException || (exception is OperationCanceledException && !ct.IsCancellationRequested);
}
