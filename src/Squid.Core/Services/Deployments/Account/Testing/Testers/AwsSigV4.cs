using System.Security.Cryptography;
using System.Text;

namespace Squid.Core.Services.Deployments.Account.Testing.Testers;

/// <summary>
/// AWS Signature Version 4 for one request (https://docs.aws.amazon.com/IAM/latest/UserGuide/reference_sigv-create-signed-request.html):
/// signs the content-type, host and x-amz-date headers and the body, and sets the Authorization header.
/// </summary>
public static class AwsSigV4
{
    private const string Algorithm = "AWS4-HMAC-SHA256";
    private const string SignedHeaders = "content-type;host;x-amz-date";

    public static void Sign(HttpRequestMessage request, string body, string contentType, string accessKey, string secretKey, string region, string service, DateTimeOffset now)
    {
        var amzDate = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'");
        var date = amzDate[..8];
        var scope = $"{date}/{region}/{service}/aws4_request";

        var canonicalRequest = string.Join("\n", request.Method.Method, CanonicalPath(request.RequestUri), CanonicalQuery(request.RequestUri), $"content-type:{contentType}\nhost:{request.RequestUri!.Host}\nx-amz-date:{amzDate}\n", SignedHeaders, Hex(SHA256.HashData(Encoding.UTF8.GetBytes(body ?? string.Empty))));
        var stringToSign = string.Join("\n", Algorithm, amzDate, scope, Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest))));
        var signature = Hex(HMACSHA256.HashData(SigningKey(secretKey, date, region, service), Encoding.UTF8.GetBytes(stringToSign)));

        request.Headers.TryAddWithoutValidation("X-Amz-Date", amzDate);
        request.Headers.TryAddWithoutValidation("Authorization", $"{Algorithm} Credential={accessKey}/{scope}, SignedHeaders={SignedHeaders}, Signature={signature}");
    }

    private static byte[] SigningKey(string secretKey, string date, string region, string service)
    {
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes("AWS4" + secretKey), Encoding.UTF8.GetBytes(date));

        foreach (var part in new[] { region, service, "aws4_request" })
            key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));

        return key;
    }

    private static string CanonicalPath(Uri uri) => string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;

    // The query string as sent, sorted by parameter (the callers send already-encoded parameters).
    private static string CanonicalQuery(Uri uri) => string.Join("&", uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).OrderBy(p => p, StringComparer.Ordinal));

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
