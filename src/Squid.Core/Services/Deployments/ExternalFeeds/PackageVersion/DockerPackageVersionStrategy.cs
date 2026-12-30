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
    internal static readonly Uri GitLabRegistryBaseUri = new("https://registry.gitlab.com/v2/");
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
        (await ReadVersionsAsync(feed, packageId, strict: false, ct).ConfigureAwait(false)).Versions;

    public Task<FeedVersionListing> ReadVersionsAsync(ExternalFeed feed, string packageId, CancellationToken ct) =>
        ReadVersionsAsync(feed, packageId, strict: true, ct);

    private async Task<FeedVersionListing> ReadVersionsAsync(
        ExternalFeed feed, string packageId, bool strict, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(packageId)) return FeedVersionListing.Of([]);

        if (!ExternalFeedProbeUri.TryNormalize(feed.FeedUri, out var baseUri))
            return strict
                ? FeedVersionListing.Failed([], $"the feed address '{ExternalFeedProbeUri.Redact(feed.FeedUri)}' is not a valid URL")
                : FeedVersionListing.Of([]);

        var v2Base = ResolveRegistryV2Base(baseUri);
        var repo = IsDockerHub(baseUri) && !packageId.Contains('/') ? $"library/{packageId}" : packageId;

        if (!IsValidRepositoryName(repo))
            return strict
                ? FeedVersionListing.Failed([], "Docker package name contains unsupported path segments.")
                : FeedVersionListing.Of([]);

        return await ListRegistryTagsAsync(feed, v2Base, repo, strict, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Page the registry's tags/list endpoint via RFC 5988 <c>rel="next"</c>
    /// links, accumulating into a single list. Obtain a bearer token on the
    /// first challenge and allow one refresh during pagination.
    /// </summary>
    private async Task<FeedVersionListing> ListRegistryTagsAsync(
        ExternalFeed feed, Uri v2Base, string repo, bool strict, CancellationToken ct)
    {
        var firstPageUrl = new Uri($"{v2Base.ToString().TrimEnd('/')}/{repo}/tags/list?n={MaxTagsPerPage}");
        var cap = PackageVersionEnumerationCap.Resolve();
        var pageBudget = Math.Max(MaxPages, (cap / 10) + 1);

        var accumulated = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var currentUri = firstPageUrl;
        string bearerToken = null;
        var tokenRefreshed = false;

        while (currentUri != null && accumulated.Count < cap)
        {
            if (visited.Count >= pageBudget || !visited.Add(currentUri.AbsoluteUri))
                return strict ? FeedVersionListing.Failed(accumulated, DockerEnumerationLimit) : FeedVersionListing.Of(accumulated);

            var headers = BuildAuthHeaders(feed, bearerToken);
            var client = CreateClient(headers);

            using var response = await client.GetAsync(currentUri.ToString(), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Unauthorized && !tokenRefreshed)
            {
                tokenRefreshed = bearerToken != null;
                bearerToken = await TryUpgradeToBearerAsync(feed, v2Base, response, repo, ct).ConfigureAwait(false);

                if (bearerToken == null)
                    return strict ? FeedVersionListing.Failed(accumulated, FeedVersionListing.HttpFailure(response)) : FeedVersionListing.Of(accumulated);

                visited.Remove(currentUri.AbsoluteUri);
                continue;
            }

            if (!response.IsSuccessStatusCode)
                return strict ? FeedVersionListing.Failed(accumulated, FeedVersionListing.HttpFailure(response)) : FeedVersionListing.Of(accumulated);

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

            var nextLink = LinkHeaderParser.ReadNextLink(response, currentUri, out var nextUri);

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

            if (!IsSameOrigin(currentUri, nextUri) || !string.IsNullOrEmpty(nextUri.UserInfo))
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

    private async Task<string> TryUpgradeToBearerAsync(
        ExternalFeed feed, Uri registry, HttpResponseMessage challengeResponse, string repo, CancellationToken ct)
    {
        var scope = $"repository:{repo}:pull";

        if (!DockerRegistryAuthHelper.TryBuildDockerTokenEndpoint(challengeResponse, registry, scope, out var tokenEndpoint)
            || !string.IsNullOrEmpty(tokenEndpoint.UserInfo))
            return null;

        var sameOrigin = IsSameOrigin(registry, tokenEndpoint);
        if (!(sameOrigin || IsDockerHubTokenEndpoint(registry, tokenEndpoint) || IsGitLabTokenEndpoint(registry, tokenEndpoint)))
            return null;

        var (success, token) = await RequestBearerTokenAsync(feed, tokenEndpoint, publicOnly: !sameOrigin, ct).ConfigureAwait(false);

        return success ? token : null;
    }

    private static bool IsDockerHubTokenEndpoint(Uri registry, Uri tokenEndpoint) =>
        IsSameOrigin(registry, DockerHubRegistryBaseUri) && tokenEndpoint.IsDefaultPort
        && string.Equals(tokenEndpoint.IdnHost, "auth.docker.io", StringComparison.OrdinalIgnoreCase);

    private static bool IsGitLabTokenEndpoint(Uri registry, Uri tokenEndpoint) =>
        IsSameOrigin(registry, GitLabRegistryBaseUri) && tokenEndpoint.IsDefaultPort
        && string.Equals(tokenEndpoint.IdnHost, "gitlab.com", StringComparison.OrdinalIgnoreCase);

    private async Task<(bool Success, string Token)> RequestBearerTokenAsync(ExternalFeed feed, Uri tokenEndpoint, bool publicOnly, CancellationToken ct)
    {
        var client = CreateClient(headers: null, publicOnly: publicOnly);
        using var tokenRequest = new HttpRequestMessage(HttpMethod.Get, tokenEndpoint);

        if (DockerRegistryAuthHelper.HasCredentials(feed))
        {
            tokenRequest.Headers.Authorization = new AuthenticationHeaderValue(
                "Basic", DockerRegistryAuthHelper.ToBasicAuthValue(feed.Username, feed.Password));
        }

        using var tokenResponse = await client.SendAsync(tokenRequest, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if (!tokenResponse.IsSuccessStatusCode) return (false, null);

        var (ok, tokenJson) = await TryReadBoundedStringAsync(tokenResponse.Content, MaxTokenResponseBytes, ct).ConfigureAwait(false);
        if (!ok) return (false, null);

        var token = DockerRegistryAuthHelper.ExtractBearerToken(tokenJson);

        return string.IsNullOrWhiteSpace(token) ? (false, null) : (true, token);
    }

    private HttpClient CreateClient(Dictionary<string, string> headers = null, bool publicOnly = false) =>
        httpClientFactory is IExternalFeedHttpClientFactory safe
            ? safe.CreateExternalFeedClient(timeout: Timeout, headers: headers, publicOnly: publicOnly)
            : httpClientFactory.CreateClient(timeout: Timeout, headers: headers);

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
