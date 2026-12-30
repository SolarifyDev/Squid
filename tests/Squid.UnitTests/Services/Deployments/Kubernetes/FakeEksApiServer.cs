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
/// EKS does: the bearer token must be <c>k8s-aws-v1.</c> + unpadded base64url of an STS GetCallerIdentity URL presigned
/// for this cluster's name (<c>x-k8s-aws-id</c>), for the expected STS host, signed within the last few minutes and still
/// inside its <c>X-Amz-Expires</c> window. Where EKS replays the URL against STS, this server checks the SigV4 signature
/// itself with the secret keys it knows (a fake STS), so a 200 proves kubectl ran the credential plugin and sent a token
/// AWS would accept. Written from the SigV4 spec, not with Squid's signer.
/// </summary>
public sealed class FakeEksApiServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _clusterName;
    private readonly string _region;
    private readonly IReadOnlyDictionary<string, string> _secretsByAccessKey;
    private readonly string _stsHost;
    private readonly TimeSpan _clockSkew;

    private FakeEksApiServer(string clusterName, string region, IReadOnlyDictionary<string, string> secretsByAccessKey, string stsHost, TimeSpan clockSkew)
    {
        (_clusterName, _region, _secretsByAccessKey, _stsHost, _clockSkew) = (clusterName, region, secretsByAccessKey, stsHost ?? $"sts.{region}.amazonaws.com", clockSkew);

        var builder = WebApplication.CreateSlimBuilder();

        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(SelfSignedCertificate())));

        _app = builder.Build();
        _app.Run(ServeAsync);
    }

    /// <param name="secretsByAccessKey">The identities this "STS" recognises: access key id → secret access key.</param>
    /// <param name="stsHost">The STS host the presigned URL must target (host[:port]); the regional AWS host by default.</param>
    /// <param name="clockSkew">How far this server's clock is ahead of the real one (to prove an expired token is refused).</param>
    public static async Task<FakeEksApiServer> StartAsync(string clusterName, string region, IReadOnlyDictionary<string, string> secretsByAccessKey, string stsHost = null, TimeSpan clockSkew = default)
    {
        var server = new FakeEksApiServer(clusterName, region, secretsByAccessKey, stsHost, clockSkew);

        await server._app.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));
        server.Url = server._app.Urls.Single();

        return server;
    }

    public string Url { get; private set; }

    /// <summary>One entry per request: the access key and signing time of an accepted token, or why it was rejected.</summary>
    public ConcurrentQueue<(bool Accepted, string Detail)> Verdicts { get; } = new();

    public bool AcceptedAny => Verdicts.Any(v => v.Accepted);

    public string Describe() => $"server verdicts: [{string.Join(" | ", Verdicts.Select(v => (v.Accepted ? "accepted " : "rejected: ") + v.Detail))}]";

    private async Task ServeAsync(HttpContext context)
    {
        var (accepted, detail) = Verify(context.Request.Headers.Authorization.ToString());
        Verdicts.Enqueue((accepted, detail));

        context.Response.StatusCode = accepted ? 200 : 401;
        context.Response.ContentType = "application/json";

        await context.Response.WriteAsync(accepted ? """{"kind":"APIVersions","versions":["v1"],"serverAddressByClientCIDRs":[]}""" : $$"""{"kind":"Status","apiVersion":"v1","status":"Failure","message":"Unauthorized: {{detail}}","reason":"Unauthorized","code":401}""");
    }

    private (bool Accepted, string Detail) Verify(string authorization)
    {
        const string prefix = "Bearer k8s-aws-v1.";

        if (!authorization.StartsWith(prefix, StringComparison.Ordinal)) return (false, $"not an EKS token: '{authorization}'");

        var payload = authorization[prefix.Length..];

        if (payload.Contains('=') || payload.Contains('+') || payload.Contains('/')) return (false, "token is not unpadded base64url");

        var url = new Uri(Encoding.UTF8.GetString(Convert.FromBase64String(payload.Replace('-', '+').Replace('_', '/').PadRight(payload.Length + (4 - payload.Length % 4) % 4, '='))));
        var query = HttpUtility.ParseQueryString(url.Query);
        var host = url.IsDefaultPort ? url.Host : url.Authority;
        var accessKey = query["X-Amz-Credential"]?.Split('/')[0] ?? string.Empty;

        if (host != _stsHost) return (false, $"wrong STS host {host}");
        if (query["Action"] != "GetCallerIdentity" || query["X-Amz-SignedHeaders"] != "host;x-k8s-aws-id") return (false, "not a GetCallerIdentity bound to x-k8s-aws-id");
        if (query["X-Amz-Expires"] != "60") return (false, $"X-Amz-Expires is {query["X-Amz-Expires"]}");
        if (!_secretsByAccessKey.TryGetValue(accessKey, out var secret)) return (false, $"signed by an unknown key {accessKey}");

        var signedAt = DateTime.ParseExact(query["X-Amz-Date"], "yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        var age = DateTime.UtcNow + _clockSkew - signedAt;

        if (age > TimeSpan.FromMinutes(15) || age < TimeSpan.FromMinutes(-5)) return (false, $"token expired: signed at {signedAt:O}, {age.TotalMinutes:F0} minutes before this server's clock");
        if (query["X-Amz-Signature"] != Signature(url, host, query["X-Amz-Date"], secret)) return (false, "signature does not match (wrong secret, cluster name or region)");

        return (true, $"{accessKey} at {query["X-Amz-Date"]}");
    }

    private string Signature(Uri url, string host, string amzDate, string secret)
    {
        var pairs = url.Query.TrimStart('?').Split('&').Where(p => !p.StartsWith("X-Amz-Signature=", StringComparison.Ordinal)).OrderBy(p => p.Split('=')[0], StringComparer.Ordinal);
        var canonical = $"GET\n/\n{string.Join("&", pairs)}\nhost:{host}\nx-k8s-aws-id:{_clusterName}\n\nhost;x-k8s-aws-id\n{Hex(SHA256.HashData(Array.Empty<byte>()))}";
        var toSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{amzDate[..8]}/{_region}/sts/aws4_request\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";

        var key = Encoding.UTF8.GetBytes("AWS4" + secret);
        foreach (var part in new[] { amzDate[..8], _region, "sts", "aws4_request" }) key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));

        return Hex(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(toSign)));
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    internal static X509Certificate2 SelfSignedCertificate()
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

    /// <summary>A port nothing listens on. Never listen on it: another test can take it first; listen on port 0 and read which one it became.</summary>
    internal static int FreePort()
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
