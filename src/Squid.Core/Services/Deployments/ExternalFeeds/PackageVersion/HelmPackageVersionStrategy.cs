using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Http;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;

public class HelmPackageVersionStrategy(ISquidHttpClientFactory httpClientFactory) : IPackageVersionStrategy
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public bool CanHandle(string feedType) =>
        !string.IsNullOrWhiteSpace(feedType) && feedType.Contains("Helm", StringComparison.OrdinalIgnoreCase);

    public async Task<List<string>> ListVersionsAsync(ExternalFeed feed, string packageId, CancellationToken ct) =>
        (await ReadListingAsync(feed, packageId, strict: false, ct).ConfigureAwait(false)).Versions;

    public Task<FeedVersionListing> ReadVersionsAsync(ExternalFeed feed, string packageId, CancellationToken ct) =>
        ReadListingAsync(feed, packageId, strict: true, ct);

    private async Task<FeedVersionListing> ReadListingAsync(
        ExternalFeed feed, string packageId, bool strict, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(packageId)) return FeedVersionListing.Of([]);

        if (!ExternalFeedProbeUri.TryNormalize(feed.FeedUri, out var baseUri))
            return strict ? FeedVersionListing.Failed([], $"the feed address '{feed.FeedUri}' is not a valid URL") : FeedVersionListing.Of([]);

        var indexUri = ExternalFeedProbeUri.AppendPath(baseUri, "index.yaml");
        var headers = BuildAuthHeaders(feed);
        var client = httpClientFactory.CreateClient(timeout: Timeout, headers: headers);

        using var response = await client.GetAsync(indexUri.ToString(), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            return strict ? FeedVersionListing.Failed([], FeedVersionListing.HttpFailure(response)) : FeedVersionListing.Of([]);

        var yaml = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!strict) return FeedVersionListing.Of(ParseChartVersions(yaml, packageId, PackageVersionEnumerationCap.Resolve()));

        try
        {
            return FeedVersionListing.Of(ParseChartVersionsStrict(yaml, packageId));
        }
        catch (Exception ex) when (ex is YamlException or InvalidOperationException)
        {
            return FeedVersionListing.Failed([], "Helm repository returned an invalid index.");
        }
    }

    /// <summary>
    /// Strict counterpart used by the trigger path. A malformed or structurally unexpected <c>index.yaml</c> is a failed listing, not an
    /// empty one, so a trigger never mistakes an unreadable index for "no newer version".
    /// </summary>
    private static List<string> ParseChartVersionsStrict(string yaml, string packageId)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));

        if (stream.Documents.Count != 1
            || stream.Documents[0].RootNode is not YamlMappingNode root
            || !root.Children.TryGetValue(new YamlScalarNode("entries"), out var node)
            || node is not YamlMappingNode entries)
            throw new InvalidOperationException("Helm repository returned an invalid index.");

        if (!entries.Children.TryGetValue(new YamlScalarNode(packageId), out var chart)) return [];

        if (chart is not YamlSequenceNode charts)
            throw new InvalidOperationException("Helm repository returned an invalid chart entry.");

        var versions = new List<string>();

        foreach (var entry in charts.Children)
        {
            if (entry is not YamlMappingNode mapping
                || !mapping.Children.TryGetValue(new YamlScalarNode("version"), out var version)
                || version is not YamlScalarNode scalar || string.IsNullOrWhiteSpace(scalar.Value))
                throw new InvalidOperationException("Helm repository returned an invalid chart version.");

            versions.Add(scalar.Value);
        }

        return versions;
    }

    private static Dictionary<string, string> BuildAuthHeaders(ExternalFeed feed)
    {
        if (string.IsNullOrWhiteSpace(feed.Username) || string.IsNullOrWhiteSpace(feed.Password))
            return null;

        var encoded = DockerRegistryAuthHelper.ToBasicAuthValue(feed.Username, feed.Password);

        return new Dictionary<string, string> { ["Authorization"] = $"Basic {encoded}" };
    }

    /// <summary>
    /// Parses Helm <c>index.yaml</c> to extract chart versions for the named
    /// chart. Helm repos serve a single index file (no pagination), so the
    /// <paramref name="enumerationCap"/> only protects against pathologically
    /// long indexes — under any reasonable repo it's never reached.
    ///
    /// <para>Handles both compact format (<c>- version: X</c>) and standard
    /// format where <c>version</c> is a standalone property at the entry indent
    /// level. Ignores nested version fields (e.g. inside <c>dependencies</c>).</para>
    /// </summary>
    internal static List<string> ParseChartVersions(string yaml, string chartName, int enumerationCap)
    {
        var versions = new List<string>();
        var inEntries = false;
        var inTargetChart = false;
        var entryPropertyIndent = -1;

        using var reader = new StringReader(yaml);

        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("entries:", StringComparison.Ordinal))
            {
                inEntries = true;
                continue;
            }

            if (!inEntries) continue;

            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
                break;

            // Chart name line: "  chartName:" (not a list item like "  - something:")
            if (line.Length > 2 && line[0] == ' ' && line[1] == ' ' && line[2] != '-' && !char.IsWhiteSpace(line[2]) && line.EndsWith(":", StringComparison.Ordinal))
            {
                var name = line.TrimStart().TrimEnd(':');
                inTargetChart = string.Equals(name, chartName, StringComparison.OrdinalIgnoreCase);
                entryPropertyIndent = -1;
                continue;
            }

            if (!inTargetChart) continue;

            var trimmed = line.TrimStart();
            var leadingSpaces = line.Length - trimmed.Length;

            // Detect entry property indent from the first list item
            if (entryPropertyIndent < 0 && trimmed.StartsWith("- ", StringComparison.Ordinal))
                entryPropertyIndent = leadingSpaces + 2;

            if (!trimmed.StartsWith("- version:", StringComparison.Ordinal) && !trimmed.StartsWith("version:", StringComparison.Ordinal))
                continue;

            // Reject nested version fields (e.g. dependency version at deeper indent)
            if (entryPropertyIndent >= 0 && leadingSpaces > entryPropertyIndent)
                continue;

            var colonIndex = trimmed.IndexOf(':', StringComparison.Ordinal);
            var versionValue = trimmed[(colonIndex + 1)..].Trim().Trim('"').Trim('\'');

            if (!string.IsNullOrWhiteSpace(versionValue))
                versions.Add(versionValue);

            if (versions.Count >= enumerationCap) break;
        }

        return versions;
    }
}
