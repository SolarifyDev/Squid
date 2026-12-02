using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// Google Cloud on two local ports, written from the protocols, not with Squid's code. On HTTP (<see cref="Url"/>): the OAuth
/// 2.0 token endpoint (<see cref="TokenUri"/>), which verifies the JWT bearer assertion — grant type, RS256 signature by a
/// live key of a known, enabled service account (looked up by <c>kid</c>), audience, scopes and Google's validity window —
/// and issues opaque access tokens; and the Kubernetes Engine API's clusters.get, which accepts only such a token with the
/// cloud-platform scope, checks project, location, cluster, the API being enabled and the caller's permission, and answers
/// with the cluster's endpoints and CA. On HTTPS (<see cref="ApiServerUrl"/>): the GKE API server, which accepts only an
/// unexpired token this Google issued with the userinfo.email scope (GKE names the caller by that email), by its own clock
/// — so a 200 proves kubectl ran squid-calamari and sent a token GKE would accept. Every request is recorded.
/// </summary>
public sealed class FakeGoogleServer : IAsyncDisposable
{
    public const string CloudPlatformScope = "https://www.googleapis.com/auth/cloud-platform";
    public const string EmailScope = "https://www.googleapis.com/auth/userinfo.email";

    private readonly WebApplication _app;
    private readonly X509Certificate2 _tls = FakeEksApiServer.SelfSignedCertificate();
    private readonly int _httpsPort;
    private readonly ConcurrentDictionary<string, (string Email, DateTimeOffset Expires, string[] Scopes)> _issued = new();

    /// <summary>A service account and the keys Google holds for it (a revoked key is not among them).</summary>
    public sealed class Account(string email, bool disabled = false, bool mayGetCluster = true)
    {
        public string Email { get; } = email;

        public bool Disabled { get; } = disabled;

        public bool MayGetCluster { get; } = mayGetCluster;

        public RSA Key { get; } = RSA.Create(2048);

        public string KeyId { get; } = Guid.NewGuid().ToString("N")[..16];

        /// <summary>The service account's JSON key file as Google issues it, with this server's token endpoint.</summary>
        public string KeyJson(string tokenUri) => JsonSerializer.Serialize(new Dictionary<string, string> { ["type"] = "service_account", ["project_id"] = "proj-1", ["private_key_id"] = KeyId, ["private_key"] = Key.ExportPkcs8PrivateKeyPem(), ["client_email"] = Email, ["client_id"] = "100000000000000000001", ["auth_uri"] = "https://accounts.google.com/o/oauth2/auth", ["token_uri"] = tokenUri, ["universe_domain"] = "googleapis.com" });
    }

    public sealed record Request(string Kind, string Path, string Body, string Verdict);

    private FakeGoogleServer(IReadOnlyList<Account> accounts)
    {
        Accounts = accounts;

        var httpPort = FakeEksApiServer.FreePort();
        _httpsPort = FakeEksApiServer.FreePort();
        var builder = WebApplication.CreateSlimBuilder();

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, httpPort);
            kestrel.Listen(IPAddress.Loopback, _httpsPort, listen => listen.UseHttps(_tls));
        });

        _app = builder.Build();
        _app.Run(ServeAsync);

        Url = $"http://127.0.0.1:{httpPort}/";
        ApiServerEndpoint = $"127.0.0.1:{_httpsPort}";
    }

    public static async Task<FakeGoogleServer> StartAsync(params Account[] accounts)
    {
        var server = new FakeGoogleServer(accounts);

        await server._app.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));

        return server;
    }

    public IReadOnlyList<Account> Accounts { get; }

    /// <summary>The Kubernetes Engine API endpoint (and the host of the token endpoint).</summary>
    public string Url { get; }

    public string TokenUri => Url + "token";

    /// <summary>The API server's address as GKE reports it: host:port, no scheme.</summary>
    public string ApiServerEndpoint { get; }

    public string ApiServerUrl => "https://" + ApiServerEndpoint;

    public (string Project, string Location, string Name) Cluster { get; set; } = ("proj-1", "europe-west1-b", "gke-1");

    /// <summary>The cluster is private: its private endpoint is the API server, its public endpoint a closed port.</summary>
    public bool PrivateCluster { get; set; }

    /// <summary>The control plane has no IP endpoint, only its DNS endpoint.</summary>
    public bool DnsEndpointOnly { get; set; }

    public bool ApiDisabled { get; set; }

    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How far the token endpoint's clock is ahead (to prove an assertion outside its window is refused).</summary>
    public TimeSpan TokenEndpointClockSkew { get; set; }

    /// <summary>How far the API server's clock is ahead (to prove an expired token is refused).</summary>
    public TimeSpan ApiServerClockSkew { get; set; }

    /// <summary>When set, the token endpoint waits this long before answering (to prove the client's timeout is bounded).</summary>
    public TimeSpan TokenDelay { get; set; }

    public ConcurrentQueue<Request> Requests { get; } = new();

    public IEnumerable<Request> Of(string kind) => Requests.Where(r => r.Kind == kind);

    public bool ApiAccepted => Of("api").Any(r => r.Verdict.StartsWith("accepted"));

    public string Describe() => string.Join("\n", Requests.Select(r => $"{r.Kind} {r.Path}: {r.Verdict}"));

    /// <summary>The service account email an access token was issued to, or null.</summary>
    public string EmailOf(string accessToken) => _issued.TryGetValue(accessToken, out var issued) ? issued.Email : null;

    private Task ServeAsync(HttpContext context)
    {
        if (context.Connection.LocalPort == _httpsPort) return ApiServerAsync(context);

        if (context.Request.Path.StartsWithSegments("/v1")) return ClustersGetAsync(context);

        return TokenEndpointAsync(context);
    }

    // === OAuth 2.0 token endpoint: POST /token ===

    private async Task TokenEndpointAsync(HttpContext context)
    {
        var body = await new StreamReader(context.Request.Body).ReadToEndAsync();
        var form = System.Web.HttpUtility.ParseQueryString(body);

        if (TokenDelay > TimeSpan.Zero) await Task.Delay(TokenDelay, context.RequestAborted).ContinueWith(_ => { });

        var (error, description, account, scopes) = Grant(context.Request, form);

        if (error != null)
        {
            Requests.Enqueue(new("token", context.Request.Path, body, $"refused: {error}: {description}"));
            await Json(context, 400, new { error, error_description = description });
            return;
        }

        var token = $"ya29.{Guid.NewGuid():N}";
        _issued[token] = (account.Email, DateTimeOffset.UtcNow + TokenLifetime, scopes);
        Requests.Enqueue(new("token", context.Request.Path, body, $"issued to {account.Email}"));

        await Json(context, 200, new { access_token = token, expires_in = (int)TokenLifetime.TotalSeconds, token_type = "Bearer" });
    }

    private (string Error, string Description, Account Account, string[] Scopes) Grant(HttpRequest request, System.Collections.Specialized.NameValueCollection form)
    {
        if (request.Method != "POST" || request.Path != "/token") return ("invalid_request", $"not a token endpoint: {request.Method} {request.Path}", null, null);
        if (form["grant_type"] != "urn:ietf:params:oauth:grant-type:jwt-bearer") return ("unsupported_grant_type", $"Invalid grant_type: {form["grant_type"]}", null, null);

        var parts = (form["assertion"] ?? string.Empty).Split('.');

        if (parts.Length != 3) return ("invalid_grant", "Invalid JWT: malformed assertion.", null, null);

        var header = JsonDocument.Parse(FromBase64Url(parts[0])).RootElement;
        var claims = JsonDocument.Parse(FromBase64Url(parts[1])).RootElement;

        return CheckSignature(header, claims, parts) ?? CheckClaims(claims);
    }

    private (string, string, Account, string[])? CheckSignature(JsonElement header, JsonElement claims, string[] parts)
    {
        if (header.GetProperty("alg").GetString() != "RS256") return ("invalid_grant", "Invalid JWT: unsupported algorithm.", null, null);

        var account = Accounts.FirstOrDefault(a => a.Email == claims.GetProperty("iss").GetString());

        if (account == null || account.Disabled) return ("invalid_grant", "Invalid grant: account not found", null, null);

        var kid = header.TryGetProperty("kid", out var k) ? k.GetString() : null;
        bool signed;
        lock (account) signed = kid == account.KeyId && account.Key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1); // an RSA instance is not safe for concurrent use

        return signed ? null : ("invalid_grant", "Invalid JWT Signature.", null, null);
    }

    private (string, string, Account, string[]) CheckClaims(JsonElement claims)
    {
        var account = Accounts.First(a => a.Email == claims.GetProperty("iss").GetString());
        var now = DateTimeOffset.UtcNow + TokenEndpointClockSkew;
        var iat = DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("iat").GetInt64());
        var exp = DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("exp").GetInt64());

        if (claims.GetProperty("aud").GetString() != TokenUri) return ("invalid_grant", "Invalid JWT: Failed audience check.", null, null);
        if (exp - iat > TimeSpan.FromHours(1) || exp <= now || iat > now.AddMinutes(5)) return ("invalid_grant", "Invalid JWT: Token must be a short-lived token (60 minutes) and in a reasonable timeframe. Check your iat and exp values in the JWT claim.", null, null);

        var scopes = (claims.TryGetProperty("scope", out var s) ? s.GetString() : string.Empty)!.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (!scopes.Contains(CloudPlatformScope)) return ("invalid_scope", "Invalid OAuth scope or ID token audience provided.", null, null);

        return (null, null, account, scopes);
    }

    // === Kubernetes Engine API: GET /v1/projects/{p}/locations/{l}/clusters/{c} ===

    private async Task ClustersGetAsync(HttpContext context)
    {
        var (status, code, reason, message) = AuthorizeClustersGet(context.Request);

        if (code != null)
        {
            Requests.Enqueue(new("clusters.get", context.Request.Path, null, $"refused: {code}"));
            await Json(context, status, new { error = new { code = status, message, status = code, details = reason == null ? Array.Empty<object>() : new object[] { new Dictionary<string, object> { ["@type"] = "type.googleapis.com/google.rpc.ErrorInfo", ["reason"] = reason, ["domain"] = "googleapis.com" } } } });
            return;
        }

        Requests.Enqueue(new("clusters.get", context.Request.Path, null, "described"));

        await Json(context, 200, ClusterResource());
    }

    private (int Status, string Code, string Reason, string Message) AuthorizeClustersGet(HttpRequest request)
    {
        var token = request.Headers.Authorization.ToString().StartsWith("Bearer ") ? request.Headers.Authorization.ToString()["Bearer ".Length..] : null;

        if (token == null || !_issued.TryGetValue(token, out var issued) || issued.Expires <= DateTimeOffset.UtcNow || !issued.Scopes.Contains(CloudPlatformScope)) return (401, "UNAUTHENTICATED", null, "Request had invalid authentication credentials.");

        var match = Regex.Match(request.Path.Value ?? string.Empty, "^/v1/projects/([^/]+)/locations/([^/]+)/clusters/([^/]+)$");

        if (request.Method != "GET" || !match.Success) return (404, "NOT_FOUND", null, $"unexpected {request.Method} {request.Path}");
        if (match.Groups[1].Value != Cluster.Project) return (403, "PERMISSION_DENIED", "IAM_PERMISSION_DENIED", $"Permission denied on resource project {match.Groups[1].Value} (or it may not exist).");
        if (ApiDisabled) return (403, "PERMISSION_DENIED", "SERVICE_DISABLED", $"Kubernetes Engine API has not been used in project {Cluster.Project} before or it is disabled.");
        if (!Accounts.Single(a => a.Email == issued.Email).MayGetCluster) return (403, "PERMISSION_DENIED", "IAM_PERMISSION_DENIED", $"Required \"container.clusters.get\" permission(s) for \"projects/{Cluster.Project}/locations/{match.Groups[2].Value}/clusters/{match.Groups[3].Value}\".");
        if (match.Groups[2].Value != Cluster.Location || match.Groups[3].Value != Cluster.Name) return (404, "NOT_FOUND", null, $"Not found: projects/{Cluster.Project}/locations/{match.Groups[2].Value}/clusters/{match.Groups[3].Value}.");

        return (200, null, null, null);
    }

    private Dictionary<string, object> ClusterResource()
    {
        var closed = $"127.0.0.1:{FakeEksApiServer.FreePort()}";
        var cluster = new Dictionary<string, object> { ["name"] = Cluster.Name, ["location"] = Cluster.Location, ["status"] = "RUNNING", ["masterAuth"] = new Dictionary<string, object> { ["clusterCaCertificate"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(_tls.ExportCertificatePem())) } };

        if (!DnsEndpointOnly) cluster["endpoint"] = PrivateCluster ? closed : ApiServerEndpoint;
        if (PrivateCluster) cluster["privateClusterConfig"] = new Dictionary<string, object> { ["enablePrivateNodes"] = true, ["privateEndpoint"] = ApiServerEndpoint };
        if (DnsEndpointOnly) cluster["controlPlaneEndpointsConfig"] = new Dictionary<string, object> { ["dnsEndpointConfig"] = new Dictionary<string, object> { ["endpoint"] = "gke-1.europe-west1.gke.goog" }, ["ipEndpointsConfig"] = new Dictionary<string, object> { ["enabled"] = false } };

        return cluster;
    }

    // === The GKE API server ===

    private async Task ApiServerAsync(HttpContext context)
    {
        var why = VerifyApiToken(context.Request.Headers.Authorization.ToString(), out var email);
        var verdict = why == null ? $"accepted {email} {context.Request.Headers.Authorization.ToString().GetHashCode()}" : $"rejected: {why}";

        Requests.Enqueue(new("api", context.Request.Path, null, verdict));

        context.Response.StatusCode = why == null ? 200 : 401;
        context.Response.ContentType = "application/json";

        await context.Response.WriteAsync(why != null ? $$"""{"kind":"Status","apiVersion":"v1","status":"Failure","message":"Unauthorized: {{why}}","reason":"Unauthorized","code":401}""" : """{"kind":"APIVersions","versions":["v1"],"serverAddressByClientCIDRs":[]}""");
    }

    private string VerifyApiToken(string authorization, out string email)
    {
        email = null;

        if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal)) return $"no bearer token ('{authorization}')";
        if (!_issued.TryGetValue(authorization["Bearer ".Length..], out var issued)) return "token not issued by this Google";
        if (issued.Expires <= DateTimeOffset.UtcNow + ApiServerClockSkew) return $"token expired at {issued.Expires:O}";
        if (!issued.Scopes.Contains(EmailScope)) return "token has no userinfo.email scope, so GKE cannot name the caller";

        email = issued.Email;

        return null;
    }

    private static byte[] FromBase64Url(string value) => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight(value.Length + (4 - value.Length % 4) % 4, '='));

    private static async Task Json(HttpContext context, int status, object body)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";

        await context.Response.WriteAsync(JsonSerializer.Serialize(body));
    }

    public async ValueTask DisposeAsync()
    {
        try { await _app.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* best-effort */ }

        await _app.DisposeAsync();
        _tls.Dispose();

        foreach (var account in Accounts) account.Key.Dispose();
    }
}
