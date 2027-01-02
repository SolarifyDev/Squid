using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Http;

namespace Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;

public class DockerPackageVersionStrategy(ISquidHttpClientFactory httpClientFactory) : IPackageVersionStrategy
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    internal static readonly Uri DockerHubRegistryBaseUri = new("https://registry-1.docker.io/v2/");
    private const int MaxTagPageBytes = 16 * 1024 * 1024;
    private const int MaxTokenResponseBytes = 64 * 1024;

    /// <summary>
    /// Tags-per-page hint asked of the registry. The reference distribution
    /// (and most clones — Harbor, ECR, GHCR) honour <c>?n=N</c> up to ~100; some
    /// implementations cap silently below that. We then follow the
    /// <c>Link: &lt;url&gt;; rel="next"</c> header until exhaustion or the
    /// enumeration sanity cap is hit. Asking for the largest reasonable page
    /// minimises round-trips for typical feeds.
    /// </summary>
    internal const int MaxTagsPerPage = 100;

    /// <summary>Hard page budget; together with the visited-URI set it stops a cyclic or hostile Link header from looping forever.</summary>
    internal const int MaxPages = 256;

    // A trigger must not pick "latest" from a list it could not finish, so a truncated listing is a failure there. Say how to lift the cap:
    // an air-gapped mirror with more tags than the default is the operator's call, not a silent wrong version.
    private static readonly string DockerEnumerationLimit =
        "Docker tag enumeration limit exceeded; cannot determine the latest version. "
        + $"Raise {PackageVersionEnumerationCap.MaxItemsEnvVar} for a registry that holds more tags.";

    public bool CanHandle(string feedType) => DockerRegistryAuthHelper.IsContainerRegistryFeed(new ExternalFeed { FeedType = feedType });

    public async Task<List<string>> ListVersionsAsync(ExternalFeed feed, string packageId, CancellationToken ct) =>
        (await ReadVersionsCoreAsync(feed, packageId, strict: false, failOnHttpError: false, ct).ConfigureAwait(false)).Versions;

    public Task<FeedVersionListing> ReadVersionsAsync(ExternalFeed feed, string packageId, CancellationToken ct) =>
        ReadVersionsCoreAsync(feed, packageId, strict: false, failOnHttpError: true, ct);

    public Task<FeedVersionListing> ReadCompleteVersionsAsync(ExternalFeed feed, string packageId, CancellationToken ct) =>
        ReadVersionsCoreAsync(feed, packageId, strict: true, failOnHttpError: true, ct);

    private async Task<FeedVersionListing> ReadVersionsCoreAsync(
        ExternalFeed feed, string packageId, bool strict, bool failOnHttpError, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(packageId)) return FeedVersionListing.Of([]);

        if (!ExternalFeedProbeUri.TryNormalize(feed.FeedUri, out var baseUri))
            return failOnHttpError
                ? FeedVersionListing.Failed([], $"the feed address '{ExternalFeedProbeUri.Redact(feed.FeedUri)}' is not a valid URL")
                : FeedVersionListing.Of([]);

        var v2Base = ResolveRegistryV2Base(baseUri);
        var repo = IsDockerHub(baseUri) && !packageId.Contains('/') ? $"library/{packageId}" : packageId;

        if (!IsValidRepositoryName(repo))
            return failOnHttpError
                ? FeedVersionListing.Failed([], "Docker package name contains unsupported path segments.")
                : FeedVersionListing.Of([]);

        return await ListRegistryTagsAsync(feed, v2Base, repo, strict, failOnHttpError, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Page the registry's tags/list endpoint via RFC 5988 <c>rel="next"</c>
    /// links, accumulating into a single list. Obtain a bearer token on the
    /// first challenge and allow one refresh during pagination.
    /// </summary>
    private async Task<FeedVersionListing> ListRegistryTagsAsync(
        ExternalFeed feed, Uri v2Base, string repo, bool strict, bool failOnHttpError, CancellationToken ct)
    {
        var firstPageUrl = new Uri($"{v2Base.ToString().TrimEnd('/')}/{repo}/tags/list?n={MaxTagsPerPage}");
        var cap = PackageVersionEnumerationCap.Resolve();
        var pageBudget = Math.Max(MaxPages, (cap / 10) + 1);

        var accumulated = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var currentUri = firstPageUrl;
        var authOrigin = v2Base;
        string bearerToken = null;
        var tokenRefreshed = false;

        while (currentUri != null && accumulated.Count < cap)
        {
            if (visited.Count >= pageBudget || !visited.Add(currentUri.AbsoluteUri))
                return strict ? FeedVersionListing.Failed(accumulated, DockerEnumerationLimit) : FeedVersionListing.Of(accumulated);

            var headers = BuildAuthHeaders(feed, bearerToken);

            using var response = await ExternalFeedHttpClient.GetFollowingRedirectsAsync(
                httpClientFactory, currentUri, Timeout, headers, publicOnly: false, ct, credentialOrigin: authOrigin).ConfigureAwait(false);

            var effectiveUri = response.RequestMessage?.RequestUri ?? currentUri;

            if (response.StatusCode == HttpStatusCode.Unauthorized && !tokenRefreshed)
            {
                tokenRefreshed = bearerToken != null;
                var upgrade = await TryUpgradeToBearerAsync(feed, effectiveUri, response, repo, ct).ConfigureAwait(false);

                if (!upgrade.Success)
                {
                    if (!failOnHttpError) return FeedVersionListing.Of(accumulated);

                    return upgrade.IsTransient
                        ? FeedVersionListing.Failed(accumulated, upgrade.Failure, isTransient: true)
                        : FeedVersionListing.Failed(accumulated, FeedVersionListing.HttpFailure(response));
                }

                bearerToken = upgrade.Token;
                authOrigin = effectiveUri;
                visited.Remove(currentUri.AbsoluteUri);
                continue;
            }

            if (!response.IsSuccessStatusCode)
                return failOnHttpError
                    ? FeedVersionListing.Failed(accumulated, FeedVersionListing.HttpFailure(response), FeedVersionListing.IsTransientStatus(response.StatusCode))
                    : FeedVersionListing.Of(accumulated);

            var (bodyOk, json) = await TryReadBoundedStringAsync(response.Content, MaxTagPageBytes, ct).ConfigureAwait(false);

            if (!bodyOk)
                return strict
                    ? FeedVersionListing.Failed(accumulated, "Docker registry response exceeded the maximum allowed size.")
                    : FeedVersionListing.Of(accumulated);

            List<string> page;
            try
            {
                page = strict ? ParseRegistryTagsStrict(json) : ParseRegistryTags(json);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return strict
                    ? FeedVersionListing.Failed(accumulated, "Docker registry returned an invalid response.")
                    : FeedVersionListing.Of(accumulated);
            }

            var overCap = accumulated.Count + page.Count > cap;
            AppendTags(accumulated, page, cap);

            var nextLink = LinkHeaderParser.ReadNextLink(response, effectiveUri, out var nextUri);

            if (nextLink == LinkHeaderParser.NextLinkStatus.Invalid)
                return strict
                    ? FeedVersionListing.Failed(accumulated, "Docker registry returned an invalid next-page link.")
                    : FeedVersionListing.Of(accumulated);

            // A next link at the tag limit means the listing is incomplete even if no tags were dropped on this page.
            if (accumulated.Count >= cap)
                return strict && (overCap || nextLink == LinkHeaderParser.NextLinkStatus.Found)
                    ? FeedVersionListing.Failed(accumulated, DockerEnumerationLimit)
                    : FeedVersionListing.Of(accumulated);

            if (nextLink == LinkHeaderParser.NextLinkStatus.Missing)
                return FeedVersionListing.Of(accumulated);

            if (!IsSameOrigin(effectiveUri, nextUri) || !string.IsNullOrEmpty(nextUri.UserInfo))
                return strict
                    ? FeedVersionListing.Failed(accumulated, "Docker registry returned a cross-origin next-page link.")
                    : FeedVersionListing.Of(accumulated);

            currentUri = nextUri;
        }

        return FeedVersionListing.Of(accumulated);
    }

    private static bool IsSameOrigin(Uri left, Uri right) =>
        left != null && right != null
        && string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.Host, right.Host, StringComparison.OrdinalIgnoreCase)
        && left.Port == right.Port;

    private static bool IsValidRepositoryName(string repo) =>
        !string.IsNullOrWhiteSpace(repo)
        && repo.Split('/').All(segment => segment.Length > 0
            && segment is not ("." or "..")
            && segment.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-'));

    private static void AppendTags(List<string> accumulated, List<string> page, int cap)
    {
        foreach (var tag in page)
        {
            if (accumulated.Count >= cap) return;

            accumulated.Add(tag);
        }
    }

    private async Task<(bool Success, string Token, string Failure, bool IsTransient)> TryUpgradeToBearerAsync(
        ExternalFeed feed, Uri registry, HttpResponseMessage challengeResponse, string repo, CancellationToken ct)
    {
        var scope = $"repository:{repo}:pull";
        var intranetFeed = await ExternalFeedHttpClient.IsIntranetHostAsync(registry, ct).ConfigureAwait(false);

        if (!DockerRegistryAuthHelper.TryBuildDockerTokenEndpoint(challengeResponse, registry, scope, intranetFeed, out var tokenEndpoint)
            || !string.IsNullOrEmpty(tokenEndpoint.UserInfo))
            return (false, null, null, false);

        var sameOrigin = IsSameOrigin(registry, tokenEndpoint);

        return await RequestBearerTokenAsync(feed, tokenEndpoint, publicOnly: !(sameOrigin || intranetFeed), ct).ConfigureAwait(false);
    }

    private async Task<(bool Success, string Token, string Failure, bool IsTransient)> RequestBearerTokenAsync(
        ExternalFeed feed, Uri tokenEndpoint, bool publicOnly, CancellationToken ct)
    {
        Dictionary<string, string> headers = null;

        if (DockerRegistryAuthHelper.HasCredentials(feed))
        {
            headers = new Dictionary<string, string>
            {
                ["Authorization"] = $"Basic {DockerRegistryAuthHelper.ToBasicAuthValue(feed.Username, feed.Password)}"
            };
        }

        using var tokenResponse = await ExternalFeedHttpClient.GetFollowingRedirectsAsync(
            httpClientFactory, tokenEndpoint, Timeout, headers, publicOnly: publicOnly, ct).ConfigureAwait(false);

        if (!tokenResponse.IsSuccessStatusCode)
            return (false, null, FeedVersionListing.HttpFailure(tokenResponse), FeedVersionListing.IsTransientStatus(tokenResponse.StatusCode));

        var (ok, tokenJson) = await TryReadBoundedStringAsync(tokenResponse.Content, MaxTokenResponseBytes, ct).ConfigureAwait(false);
        if (!ok) return (false, null, null, false);

        var token = DockerRegistryAuthHelper.ExtractBearerToken(tokenJson);

        return string.IsNullOrWhiteSpace(token) ? (false, null, null, false) : (true, token, null, false);
    }

    private static async Task<(bool Ok, string Content)> TryReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes) return (false, null);

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0) break;

            total += read;
            if (total > maxBytes) return (false, null);

            buffer.Write(chunk, 0, read);
        }

        return (true, System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
    }

    private static Dictionary<string, string> BuildAuthHeaders(ExternalFeed feed, string bearerToken)
    {
        if (!string.IsNullOrEmpty(bearerToken))
            return new Dictionary<string, string> { ["Authorization"] = $"Bearer {bearerToken}" };

        if (!DockerRegistryAuthHelper.HasCredentials(feed)) return null;

        var encoded = DockerRegistryAuthHelper.ToBasicAuthValue(feed.Username, feed.Password);

        return new Dictionary<string, string> { ["Authorization"] = $"Basic {encoded}" };
    }

    internal static Uri ResolveRegistryV2Base(Uri baseUri)
    {
        if (IsDockerHub(baseUri)) return DockerHubRegistryBaseUri;

        return ExternalFeedProbeUri.EnsureEndsWithPathSegment(baseUri, "v2");
    }

    internal static bool IsDockerHub(Uri baseUri) =>
        baseUri.IdnHost.Equals("docker.io", StringComparison.OrdinalIgnoreCase)
        || baseUri.IdnHost.EndsWith(".docker.io", StringComparison.OrdinalIgnoreCase)
        || baseUri.IdnHost.Equals("docker.com", StringComparison.OrdinalIgnoreCase)
        || baseUri.IdnHost.EndsWith(".docker.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Pure parser for one tags/list page. NO truncation here — pre-sort
    /// truncation was the cause of a real production bug where a freshly pushed
    /// <c>1.1.0</c> never appeared in dropdowns because Docker registries return
    /// tags in lexicographic order and 30 lex-earlier <c>1.0.x-N</c> tags filled
    /// the cap before semver sort. Ordering and take are now exclusively in
    /// <see cref="PackageVersionFilter.Apply"/>.
    /// </summary>
    internal static List<string> ParseRegistryTags(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (!root.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array)
                return [];

            var result = new List<string>();

            foreach (var item in tags.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;

                result.Add(item.GetString());
            }

            return result;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Strict counterpart used by the trigger path: an answer that cannot be read is reported as a failed listing instead of an empty
    /// one, so a trigger never mistakes a broken registry answer for "no newer version".
    /// </summary>
    private static List<string> ParseRegistryTagsStrict(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Docker registry returned an invalid response.");

        if (!root.TryGetProperty("tags", out var tags))
            throw new InvalidOperationException("Docker registry returned an invalid response.");

        if (tags.ValueKind == JsonValueKind.Null) return [];

        if (tags.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Docker registry returned an invalid response.");

        var result = new List<string>();

        foreach (var item in tags.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("Docker registry returned an invalid response.");

            result.Add(item.GetString());
        }

        return result;
    }
}
