using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// A local Kubernetes API server (HTTPS: kubectl only sends exec-plugin credentials over TLS) that authenticates the way
/// EKS does: the bearer token must be <c>k8s-aws-v1.</c> + base64url of an STS GetCallerIdentity URL presigned for this
/// cluster's name. Where EKS replays the URL against STS, this server checks the signature itself with the one secret key
/// it knows (a fake STS), so a 200 proves kubectl ran the credential plugin and sent a token AWS would accept. Written
/// from the SigV4 spec, not with Squid's signer.
/// </summary>
public sealed class FakeEksApiServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _clusterName;
    private readonly string _region;
    private readonly string _accessKey;
    private readonly string _secretKey;

    private FakeEksApiServer(string clusterName, string region, string accessKey, string secretKey)
    {
        (_clusterName, _region, _accessKey, _secretKey) = (clusterName, region, accessKey, secretKey);

        var port = FreePort();
        var builder = WebApplication.CreateSlimBuilder();

        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, port, listen => listen.UseHttps(SelfSignedCertificate())));

        _app = builder.Build();
        _app.Run(ServeAsync);

        Url = $"https://127.0.0.1:{port}";
    }

    public static async Task<FakeEksApiServer> StartAsync(string clusterName, string region, string accessKey, string secretKey)
    {
        var server = new FakeEksApiServer(clusterName, region, accessKey, secretKey);

        await server._app.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));

        return server;
    }

    public string Url { get; }

    /// <summary>One entry per request: null when the token verified, else why it was rejected.</summary>
    public ConcurrentQueue<string> Verdicts { get; } = new();

    public bool AcceptedAny => Verdicts.Any(v => v == null);

    public string Describe() => $"server verdicts: [{string.Join(" | ", Verdicts.Select(v => v ?? "accepted"))}]";

    private async Task ServeAsync(HttpContext context)
    {
        var rejection = Verify(context.Request.Headers.Authorization.ToString());
        Verdicts.Enqueue(rejection);

        context.Response.StatusCode = rejection == null ? 200 : 401;
        context.Response.ContentType = "application/json";

        await context.Response.WriteAsync(rejection == null ? """{"kind":"APIVersions","versions":["v1"],"serverAddressByClientCIDRs":[]}""" : $$"""{"kind":"Status","apiVersion":"v1","status":"Failure","message":"Unauthorized: {{rejection}}","reason":"Unauthorized","code":401}""");
    }

    private string Verify(string authorization)
    {
        const string prefix = "Bearer k8s-aws-v1.";

        if (!authorization.StartsWith(prefix, StringComparison.Ordinal)) return $"not an EKS token: '{authorization}'";

        var payload = authorization[prefix.Length..];

        if (payload.Contains('=') || payload.Contains('+') || payload.Contains('/')) return "token is not unpadded base64url";

        var url = new Uri(Encoding.UTF8.GetString(Convert.FromBase64String(payload.Replace('-', '+').Replace('_', '/').PadRight(payload.Length + (4 - payload.Length % 4) % 4, '='))));
        var query = HttpUtility.ParseQueryString(url.Query);

        if (url.Host != $"sts.{_region}.amazonaws.com") return $"wrong STS host {url.Host}";
        if (query["Action"] != "GetCallerIdentity" || query["X-Amz-SignedHeaders"] != "host;x-k8s-aws-id") return "not a GetCallerIdentity bound to x-k8s-aws-id";
        if (query["X-Amz-Expires"] != "60") return $"X-Amz-Expires is {query["X-Amz-Expires"]}";
        if (query["X-Amz-Credential"]?.StartsWith(_accessKey + "/", StringComparison.Ordinal) != true) return $"signed by an unknown key {query["X-Amz-Credential"]}";

        var signedAt = DateTime.ParseExact(query["X-Amz-Date"], "yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);

        if (Math.Abs((DateTime.UtcNow - signedAt).TotalMinutes) > 5) return $"signed at {signedAt:O}, too far from now";

        return query["X-Amz-Signature"] == Signature(url, query["X-Amz-Date"]) ? null : "signature does not match (wrong secret, cluster name or region)";
    }

    private string Signature(Uri url, string amzDate)
    {
        var pairs = url.Query.TrimStart('?').Split('&').Where(p => !p.StartsWith("X-Amz-Signature=", StringComparison.Ordinal)).OrderBy(p => p.Split('=')[0], StringComparer.Ordinal);
        var canonical = $"GET\n/\n{string.Join("&", pairs)}\nhost:{url.Host}\nx-k8s-aws-id:{_clusterName}\n\nhost;x-k8s-aws-id\n{Hex(SHA256.HashData(Array.Empty<byte>()))}";
        var toSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{amzDate[..8]}/{_region}/sts/aws4_request\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";

        var key = Encoding.UTF8.GetBytes("AWS4" + _secretKey);
        foreach (var part in new[] { amzDate[..8], _region, "sts", "aws4_request" }) key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));

        return Hex(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(toSign)));
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private static X509Certificate2 SelfSignedCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());

        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));

        // An ephemeral key cannot serve TLS on every platform; round-trip through PKCS#12 to get a usable one.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null);
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        return port;
    }

    public async ValueTask DisposeAsync()
    {
        try { await _app.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* best-effort */ }

        await _app.DisposeAsync();
    }
}
