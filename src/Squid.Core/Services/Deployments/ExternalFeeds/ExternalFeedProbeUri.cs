namespace Squid.Core.Services.Deployments.ExternalFeeds;

public static class ExternalFeedProbeUri
{
    public static bool TryNormalize(string rawFeedUri, out Uri normalizedBaseUri)
    {
        normalizedBaseUri = null;

        if (string.IsNullOrWhiteSpace(rawFeedUri))
            return false;

        rawFeedUri = rawFeedUri.Trim();

        if (!Uri.TryCreate(rawFeedUri, UriKind.Absolute, out var parsed))
            return false;

        if (!IsHttpOrHttps(parsed))
            return false;

        normalizedBaseUri = Normalize(parsed);
        return true;
    }

    /// <summary>Helm can name a chart on an OCI registry (<c>oci://host/repo</c>); that address is served by the registry API, not an HTTP index.</summary>
    public static bool IsOciChartReference(string rawFeedUri) =>
        rawFeedUri?.TrimStart().StartsWith("oci://", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Removes credentials embedded in a feed address before it is written to a failure reason or run history.</summary>
    public static string Redact(string rawFeedUri)
    {
        if (string.IsNullOrWhiteSpace(rawFeedUri)) return rawFeedUri;

        if (Uri.TryCreate(rawFeedUri.Trim(), UriKind.Absolute, out var uri))
        {
            if (string.IsNullOrEmpty(uri.UserInfo)) return uri.AbsoluteUri;

            var builder = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty };

            return builder.Uri.AbsoluteUri;
        }

        var schemeEnd = rawFeedUri.IndexOf("//", StringComparison.Ordinal);

        if (schemeEnd < 0) return rawFeedUri;

        var authorityStart = schemeEnd + 2;
        var authorityEnd = rawFeedUri.IndexOfAny(['/', '?', '#'], authorityStart);
        var authoritySpan = authorityEnd < 0
            ? rawFeedUri.AsSpan(authorityStart)
            : rawFeedUri.AsSpan(authorityStart, authorityEnd - authorityStart);
        var relativeAt = authoritySpan.LastIndexOf('@');

        return relativeAt < 0 ? rawFeedUri
            : string.Concat(rawFeedUri.AsSpan(0, authorityStart), rawFeedUri.AsSpan(authorityStart + relativeAt + 1));
    }

    public static Uri AppendPath(Uri normalizedBaseUri, string relativePath)    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return normalizedBaseUri;

        return new Uri(normalizedBaseUri, relativePath.TrimStart('/'));
    }

    public static Uri EnsureEndsWithPathSegment(Uri normalizedBaseUri, string segment)
    {
        if (normalizedBaseUri == null || string.IsNullOrWhiteSpace(segment))
            return normalizedBaseUri;

        return EndsWithPathSegment(normalizedBaseUri, segment)
            ? normalizedBaseUri
            : AppendPath(normalizedBaseUri, segment);
    }

    public static bool EndsWithPathSegment(Uri normalizedBaseUri, string segment)
    {
        if (normalizedBaseUri == null || string.IsNullOrWhiteSpace(segment))
            return false;

        var normalizedSegment = $"/{segment.Trim().Trim('/')}";
        var path = normalizedBaseUri.AbsolutePath.TrimEnd('/');

        return path.EndsWith(normalizedSegment, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHttpOrHttps(Uri uri) =>
        uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
        uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private static Uri Normalize(Uri uri)
    {
        if (uri.AbsolutePath.EndsWith("/", StringComparison.Ordinal))
            return uri;

        if (LooksLikeFilePath(uri.AbsolutePath))
            return uri;

        var builder = new UriBuilder(uri) { Path = $"{uri.AbsolutePath}/" };
        return builder.Uri;
    }

    private static bool LooksLikeFilePath(string absolutePath)
    {
        var lastSlash = absolutePath.LastIndexOf('/');
        var segment = lastSlash >= 0 ? absolutePath[(lastSlash + 1)..] : absolutePath;

        return segment.Contains('.', StringComparison.Ordinal);
    }
}
