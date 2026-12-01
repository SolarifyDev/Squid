using System.Security.Cryptography;
using System.Text;

namespace Squid.CloudAuth.Aws;

/// <summary>
/// AWS Signature Version 4 (https://docs.aws.amazon.com/IAM/latest/UserGuide/reference_sigv.html) for one credential, region
/// and service: <see cref="Sign"/> authorizes a request with headers, <see cref="Presign"/> builds a URL that carries its
/// own authorization in the query string (what <c>aws eks get-token</c> wraps into an EKS token). Both build the canonical
/// request and signature the same way; only where the authorization travels differs.
/// </summary>
public sealed class AwsSigV4(AwsSigningCredentials credentials, string region, string service)
{
    public const string Algorithm = "AWS4-HMAC-SHA256";
    public const string UnsignedPayload = "UNSIGNED-PAYLOAD";

    public static readonly string EmptyPayloadHash = Hash(string.Empty);

    public void Sign(HttpRequestMessage request, string body, string contentType, DateTimeOffset now)
    {
        var amzDate = AmzDate(now);
        var headers = BaseHeaders(request.RequestUri, amzDate);

        if (contentType != null) headers["content-type"] = contentType;
        if (credentials.HasSessionToken) headers["x-amz-security-token"] = credentials.SessionToken;

        var query = QueryPairs(request.RequestUri.Query);
        var signature = Signature(request.Method.Method, request.RequestUri, query, headers, Hash(body ?? string.Empty), amzDate);

        request.Headers.TryAddWithoutValidation("X-Amz-Date", amzDate);
        if (credentials.HasSessionToken) request.Headers.TryAddWithoutValidation("X-Amz-Security-Token", credentials.SessionToken);
        request.Headers.TryAddWithoutValidation("Authorization", $"{Algorithm} Credential={credentials.AccessKeyId}/{Scope(amzDate)}, SignedHeaders={SignedHeaderNames(headers)}, Signature={signature}");
    }

    /// <summary>
    /// The URL with the query-string authorization appended in the order the AWS SDKs write it. <paramref name="headers"/>
    /// are the extra headers the URL is signed for (beside host); whoever sends the URL must send them too.
    /// </summary>
    public string Presign(Uri url, IReadOnlyDictionary<string, string> headers, int expiresSeconds, DateTimeOffset now, string payloadHash = null)
    {
        var amzDate = AmzDate(now);
        var signedHeaders = BaseHeaders(url, amzDate: null);

        foreach (var (name, value) in headers) signedHeaders[name.ToLowerInvariant()] = value;

        var query = QueryPairs(url.Query).Concat(AuthorizationPairs(amzDate, expiresSeconds, SignedHeaderNames(signedHeaders))).ToList();
        var signature = Signature("GET", url, query, signedHeaders, payloadHash ?? EmptyPayloadHash, amzDate);

        return $"{url.GetLeftPart(UriPartial.Path)}?{string.Join("&", query.Select(p => $"{p.Name}={p.Value}"))}&X-Amz-Signature={signature}";
    }

    private IEnumerable<(string Name, string Value)> AuthorizationPairs(string amzDate, int expiresSeconds, string signedHeaderNames)
    {
        yield return ("X-Amz-Algorithm", Algorithm);
        yield return ("X-Amz-Credential", Encode($"{credentials.AccessKeyId}/{Scope(amzDate)}"));
        yield return ("X-Amz-Date", amzDate);
        yield return ("X-Amz-Expires", expiresSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        yield return ("X-Amz-SignedHeaders", Encode(signedHeaderNames));

        if (credentials.HasSessionToken) yield return ("X-Amz-Security-Token", Encode(credentials.SessionToken));
    }

    private string Signature(string method, Uri uri, IEnumerable<(string Name, string Value)> query, SortedDictionary<string, string> headers, string payloadHash, string amzDate)
    {
        var canonicalQuery = string.Join("&", query.OrderBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Value, StringComparer.Ordinal).Select(p => $"{p.Name}={p.Value}"));
        var canonicalHeaders = string.Concat(headers.Select(h => $"{h.Key}:{h.Value.Trim()}\n"));
        var canonicalRequest = string.Join("\n", method, CanonicalPath(uri), canonicalQuery, canonicalHeaders, SignedHeaderNames(headers), payloadHash);
        var stringToSign = string.Join("\n", Algorithm, amzDate, Scope(amzDate), Hash(canonicalRequest));

        return Hex(HMACSHA256.HashData(SigningKey(amzDate[..8]), Encoding.UTF8.GetBytes(stringToSign)));
    }

    private byte[] SigningKey(string date)
    {
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes("AWS4" + credentials.SecretAccessKey), Encoding.UTF8.GetBytes(date));

        foreach (var part in new[] { region, service, "aws4_request" })
            key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));

        return key;
    }

    private static SortedDictionary<string, string> BaseHeaders(Uri uri, string amzDate)
    {
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["host"] = uri.IsDefaultPort ? uri.Host : uri.Authority };

        if (amzDate != null) headers["x-amz-date"] = amzDate;

        return headers;
    }

    private string Scope(string amzDate) => $"{amzDate[..8]}/{region}/{service}/aws4_request";

    private static string SignedHeaderNames(SortedDictionary<string, string> headers) => string.Join(";", headers.Keys);

    private static string AmzDate(DateTimeOffset now) => now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static string CanonicalPath(Uri uri) => string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;

    // The query string as sent: callers pass already-encoded parameters.
    private static IEnumerable<(string Name, string Value)> QueryPairs(string query) => query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).Select(p => (p[0], p.Length > 1 ? p[1] : string.Empty));

    /// <summary>RFC 3986 encoding, which is what SigV4 requires (unreserved characters stay, everything else is %XX).</summary>
    public static string Encode(string value) => Uri.EscapeDataString(value);

    private static string Hash(string value) => Hex(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
