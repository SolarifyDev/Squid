using System.Net;

namespace Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;

/// <summary>
/// The versions a feed listed for a package and, when the listing did not complete, why (an HTTP status, a refused credential, an unreadable
/// answer): <see cref="Versions"/> then holds only what was read before it stopped. A caller that needs the whole list (a release choosing the
/// latest version) treats a failure as the feed being unreachable; the version picker keeps showing what was read, as it always did.
/// </summary>
public sealed record FeedVersionListing(List<string> Versions, string Failure, bool IsTransient = false)
{
    public bool Completed => Failure == null;

    public static FeedVersionListing Of(List<string> versions) => new(versions, null);

    public static FeedVersionListing Failed(List<string> partial, string failure, bool isTransient = false) => new(partial, failure, isTransient);

    /// <summary>"HTTP 401 Unauthorized" from <paramref name="response"/>, the reason a non-success answer stopped a listing.</summary>
    public static string HttpFailure(HttpResponseMessage response) => $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd();

    public static bool IsTransientStatus(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.TooManyRequests || (int)statusCode >= 500;
}
