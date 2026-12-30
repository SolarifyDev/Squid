using System.IO.Compression;
using System.Text;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Http;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;

public class HelmPackageVersionStrategy(ISquidHttpClientFactory httpClientFactory) : IPackageVersionStrategy
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // Streaming keeps memory bounded, but an endless index still burns network and CPU: stop at 32 MB unless an operator raises it, up to a
    // hard limit that covers the largest public indexes (Bitnami-class indexes run past 100 MB).
    internal const int DefaultMaxIndexBytes = 32 * 1024 * 1024;
    internal const int MinIndexBytes = 1024;
    internal const int MaxIndexBytesHardLimit = 128 * 1024 * 1024;
    internal const string MaxIndexBytesEnvVar = "SQUID_HELM_INDEX_MAX_BYTES";

    internal const string HelmOciUnsupported =
        "Helm OCI chart references are not supported for version listing; add the registry as a Container Registry feed instead.";

    public bool CanHandle(string feedType) =>
        !string.IsNullOrWhiteSpace(feedType) && feedType.Contains("Helm", StringComparison.OrdinalIgnoreCase);

    public async Task<List<string>> ListVersionsAsync(ExternalFeed feed, string packageId, CancellationToken ct) =>
        (await ReadListingAsync(feed, packageId, strict: false, ct).ConfigureAwait(false)).Versions;

    public Task<FeedVersionListing> ReadVersionsAsync(ExternalFeed feed, string packageId, CancellationToken ct) =>
        ReadListingAsync(feed, packageId, strict: true, ct);

    /// <summary>The size cap is read per call so an operator can raise it without a restart; a hard limit keeps a typo from removing the guard.</summary>
    internal static int ResolveMaxIndexBytes()
    {
        var raw = System.Environment.GetEnvironmentVariable(MaxIndexBytesEnvVar);

        return int.TryParse(raw, out var parsed) && parsed > 0
            ? Math.Clamp(parsed, MinIndexBytes, MaxIndexBytesHardLimit)
            : DefaultMaxIndexBytes;
    }

    private async Task<FeedVersionListing> ReadListingAsync(
        ExternalFeed feed, string packageId, bool strict, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(packageId)) return FeedVersionListing.Of([]);

        // A Helm OCI reference is not an HTTP index: its versions live behind the container registry API, which Squid lists only for
        // Container Registry feeds. Say so instead of reporting the address as a malformed URL.
        if (ExternalFeedProbeUri.IsOciChartReference(feed.FeedUri))
            return strict
                ? FeedVersionListing.Failed([], HelmOciUnsupported)
                : FeedVersionListing.Of([]);

        if (!ExternalFeedProbeUri.TryNormalize(feed.FeedUri, out var baseUri))
            return strict ? FeedVersionListing.Failed([], $"the feed address '{ExternalFeedProbeUri.Redact(feed.FeedUri)}' is not a valid URL") : FeedVersionListing.Of([]);

        var indexUri = ExternalFeedProbeUri.AppendPath(baseUri, "index.yaml");
        var headers = BuildAuthHeaders(feed) ?? [];
        // The cap counts the bytes that reach the parser, so ask for the uncompressed representation instead of guessing at gzip sizes.
        headers["Accept-Encoding"] = "identity";
        var client = httpClientFactory.CreateClient(timeout: Timeout, headers: headers);

        using var response = await client.GetAsync(indexUri.ToString(), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            return strict ? FeedVersionListing.Failed([], FeedVersionListing.HttpFailure(response)) : FeedVersionListing.Of([]);

        var cap = PackageVersionEnumerationCap.Resolve();
        var limit = ResolveMaxIndexBytes();

        try
        {
            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            // YamlDotNet reads synchronously. Close the underlying response on cancellation so a stalled read can finish.
            using var interrupt = ct.Register(body.Dispose);
            await using var decoded = Decode(body, response.Content.Headers.ContentEncoding);
            using var reader = new StreamReader(new BoundedReadStream(decoded, limit, ct), Encoding.UTF8);

            var scan = ScanChartVersions(reader, packageId, cap);
            ct.ThrowIfCancellationRequested();

            // A strict caller must never act on a truncated list; the picker keeps the partial answer it always showed.
            if (strict && scan.Truncated)
                return FeedVersionListing.Failed(scan.Versions, EnumerationLimitFailure(cap));

            return FeedVersionListing.Of(scan.Versions);
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is IOException or YamlException or InvalidOperationException)
        {
            throw new OperationCanceledException("Helm index reading was cancelled.", ex, ct);
        }
        catch (HelmIndexTooLargeException)
        {
            return strict
                ? FeedVersionListing.Failed([], $"Helm index is too large to inspect safely (limit {limit} bytes); raise {MaxIndexBytesEnvVar} if this repository needs a larger index.")
                : FeedVersionListing.Of([]);
        }
        catch (Exception ex) when (ex is YamlException or InvalidOperationException)
        {
            return strict ? FeedVersionListing.Failed([], "Helm repository returned an invalid index.") : FeedVersionListing.Of([]);
        }
    }

    private static string EnumerationLimitFailure(int cap) =>
        $"Helm chart version enumeration limit exceeded ({cap}); raise {PackageVersionEnumerationCap.MaxItemsEnvVar} if this chart has more versions.";

    /// <summary>
    /// Walks the YAML event stream, so only the target chart's versions are kept and every other chart is skipped without being built.
    /// A malformed or structurally unexpected <c>index.yaml</c> is an exception, not an empty list: the strict caller turns it into a
    /// failed listing so a trigger never mistakes an unreadable index for "no newer version".
    /// </summary>
    private static ChartVersionScan ScanChartVersions(TextReader reader, string packageId, int enumerationCap)
    {
        var parser = new Parser(reader);

        Expect<StreamStart>(parser);
        Expect<DocumentStart>(parser);
        Expect<MappingStart>(parser);

        ChartVersionScan? scan = null;

        while (ReadKey(parser) is { } key)
        {
            if (string.Equals(key, "entries", StringComparison.Ordinal))
                scan = ReadEntries(parser, packageId, enumerationCap);
            else
                SkipValue(parser);
        }

        Expect<DocumentEnd>(parser);

        // A second document means the answer is not a Helm index, however well the first one parsed.
        if (Next(parser) is not StreamEnd)
            throw new InvalidOperationException("Helm repository returned an invalid index.");

        return scan ?? throw new InvalidOperationException("Helm repository returned an invalid index.");
    }

    /// <summary>The cap counts decompressed bytes, so a compressed index cannot expand past the limit unnoticed.</summary>
    private static Stream Decode(Stream body, ICollection<string> contentEncoding)
    {
        foreach (var encoding in contentEncoding.Reverse())
        {
            body = encoding.ToLowerInvariant() switch
            {
                "gzip" => new GZipStream(body, CompressionMode.Decompress),
                "deflate" => new ZLibStream(body, CompressionMode.Decompress),
                "br" => new BrotliStream(body, CompressionMode.Decompress),
                _ => body
            };
        }

        return body;
    }

    /// <summary>Counts the bytes the parser actually reads, so a missing or lying Content-Length cannot bypass the cap.</summary>
    private sealed class BoundedReadStream(Stream inner, int limit, CancellationToken ct) : Stream
    {
        private int _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ct.ThrowIfCancellationRequested();
            var read = inner.Read(buffer, offset, count);
            Count(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
            var read = await inner.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
            Count(read);
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        private void Count(int read)
        {
            _read += read;
            if (_read > limit) throw new HelmIndexTooLargeException();
        }
    }

    private sealed class HelmIndexTooLargeException : Exception;

    private readonly record struct ChartVersionScan(List<string> Versions, bool Truncated);

    private static ChartVersionScan ReadEntries(IParser parser, string packageId, int enumerationCap)
    {
        var entries = Next(parser);

        // An anchorless null or an empty collection means the index names no charts; it is not a structural error.
        if (entries is Scalar empty && IsNull(empty)) return new([], false);
        if (entries is SequenceStart)
        {
            if (Next(parser) is SequenceEnd) return new([], false);

            throw new InvalidOperationException("Helm repository returned an invalid index.");
        }

        if (entries is not MappingStart)
            throw new InvalidOperationException("Helm repository returned an invalid index.");

        ChartVersionScan? scan = null;

        while (ReadKey(parser) is { } chart)
        {
            // A Helm index lists each chart once; if a duplicate key appears, read the first occurrence and skip the rest.
            if (scan == null && string.Equals(chart, packageId, StringComparison.OrdinalIgnoreCase))
                scan = ReadChartVersions(parser, enumerationCap);
            else
                SkipValue(parser);
        }

        return scan ?? new([], false);
    }

    private static ChartVersionScan ReadChartVersions(IParser parser, int enumerationCap)
    {
        var versions = new List<string>();
        var chart = Next(parser);

        if (chart is Scalar value)
        {
            // `chart:` with nothing after it, `chart: null` and `chart: ~` are an empty chart. Any other scalar is an entry a trigger cannot read.
            return IsNull(value)
                ? new(versions, false)
                : throw new InvalidOperationException("Helm repository returned an invalid chart entry.");
        }

        if (chart is not SequenceStart)
            throw new InvalidOperationException("Helm repository returned an invalid chart entry.");

        var truncated = false;

        while (true)
        {
            var item = Next(parser);

            if (item is SequenceEnd) break;

            // Past the cap the answer is already truncated. Null items are ignored; anything else proves there is a version we did not read.
            if (versions.Count >= enumerationCap)
            {
                if (item is Scalar beyond && IsNull(beyond)) continue;

                truncated = true;
                SkipNode(parser, item);
                continue;
            }

            if (item is Scalar scalar)
            {
                if (IsNull(scalar)) continue;

                throw new InvalidOperationException("Helm repository returned an invalid chart version.");
            }

            if (item is not MappingStart)
                throw new InvalidOperationException("Helm repository returned an invalid chart version.");

            string version = null;

            while (ReadKey(parser) is { } property)
            {
                if (!string.Equals(property, "version", StringComparison.Ordinal))
                {
                    SkipValue(parser);
                    continue;
                }

                if (Next(parser) is not Scalar found || string.IsNullOrWhiteSpace(found.Value))
                    throw new InvalidOperationException("Helm repository returned an invalid chart version.");

                version = found.Value;
            }

            versions.Add(version ?? throw new InvalidOperationException("Helm repository returned an invalid chart version."));
        }

        return new(versions, truncated);
    }

    /// <summary>The next event: a value or key the parser is positioned on, or a failure the caller never mistakes for an empty answer.</summary>
    private static ParsingEvent Next(IParser parser) =>
        parser.MoveNext()
            ? parser.Current
            : throw new InvalidOperationException("Helm repository returned an invalid index.");

    private static T Expect<T>(IParser parser) where T : ParsingEvent =>
        Next(parser) is T expected ? expected : throw new InvalidOperationException("Helm repository returned an invalid index.");

    /// <summary>Reads a mapping key, or <c>null</c> once the mapping ends.</summary>
    private static string ReadKey(IParser parser) =>
        Next(parser) switch
        {
            MappingEnd => null,
            Scalar key => key.Value,
            _ => throw new InvalidOperationException("Helm repository returned an invalid index.")
        };

    /// <summary>Discards the value that follows a key without interpreting it.</summary>
    private static void SkipValue(IParser parser) => SkipNode(parser, Next(parser));

    /// <summary>Discards one value node: a scalar as-is, or a whole mapping/sequence already opened by <paramref name="node"/>.</summary>
    private static void SkipNode(IParser parser, ParsingEvent node)
    {
        if (node is not (MappingStart or SequenceStart)) return;

        for (var depth = 1; depth > 0;)
        {
            depth += Next(parser) switch
            {
                MappingStart or SequenceStart => 1,
                MappingEnd or SequenceEnd => -1,
                _ => 0
            };
        }
    }

    /// <summary>A plain YAML null scalar (<c>null</c>, <c>~</c>, or nothing) is an empty node, not a value to interpret.</summary>
    private static bool IsNull(Scalar scalar) =>
        string.IsNullOrEmpty(scalar.Value) || scalar.Value is "~" or "null" or "Null" or "NULL";

    private static Dictionary<string, string> BuildAuthHeaders(ExternalFeed feed)
    {
        if (string.IsNullOrWhiteSpace(feed.Username) || string.IsNullOrWhiteSpace(feed.Password))
            return null;

        var encoded = DockerRegistryAuthHelper.ToBasicAuthValue(feed.Username, feed.Password);

        return new Dictionary<string, string> { ["Authorization"] = $"Basic {encoded}" };
    }

    /// <summary>String seam for tests; production parses the HTTP response stream directly.</summary>
    internal static List<string> ParseChartVersions(string yaml, string chartName, int enumerationCap) =>
        ScanChartVersions(new StringReader(yaml), chartName, enumerationCap).Versions;
}
