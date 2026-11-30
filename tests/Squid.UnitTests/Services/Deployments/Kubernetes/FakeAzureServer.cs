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
/// Azure on two local ports, written from the protocols, not with Squid's code. On HTTP (<see cref="Url"/>, the authority
/// host and Resource Manager the test points squid-calamari at): Microsoft Entra ID's v2.0 token endpoint, which checks
/// tenant, application, client secret or federated assertion (and its expiry), grant type and scope, and issues RS256 JWTs;
/// and Azure Resource Manager's List Cluster User Credentials, which checks the bearer token's signature, audience and
/// expiry, the subscription / resource group / cluster and the caller's permission, and answers with the cluster's
/// kubeconfig. On HTTPS (<see cref="ApiServerUrl"/>): the AKS API server, which accepts only a JWT this Entra ID signed,
/// for the cluster's server application, unexpired by its own clock — so a 200 proves kubectl ran squid-calamari and
/// sent a token AKS would accept. Every request is recorded.
/// </summary>
public sealed class FakeAzureServer : IAsyncDisposable
{
    public const string DefaultServerId = "6dae42f8-4368-4678-94ff-3960e28e3630";

    private readonly WebApplication _app;
    private readonly X509Certificate2 _tls = FakeEksApiServer.SelfSignedCertificate();
    private readonly RSA _signingKey = RSA.Create(2048);
    private readonly object _signingLock = new(); // an RSA instance is not safe for concurrent use
    private readonly int _httpsPort;

    public sealed record App(string TenantId, string ClientId, string Secret = null, string FederatedToken = null, bool Disabled = false, bool MayListClusterCredentials = true);

    public sealed record Request(string Kind, string Path, string Body, string Authorization, string Verdict);

    private FakeAzureServer(IReadOnlyList<App> apps)
    {
        Apps = apps;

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
        ApiServerUrl = $"https://127.0.0.1:{_httpsPort}";
    }

    public static async Task<FakeAzureServer> StartAsync(params App[] apps)
    {
        var server = new FakeAzureServer(apps);

        await server._app.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));

        return server;
    }

    public IReadOnlyList<App> Apps { get; }

    /// <summary>Entra ID's authority host and Resource Manager's endpoint: one local HTTP server answers both.</summary>
    public string Url { get; }

    public string ApiServerUrl { get; }

    /// <summary>The resource a Resource Manager token is issued for: <see cref="Url"/> without its trailing slash.</summary>
    public string ArmResource => Url.TrimEnd('/');

    public string ServerId { get; set; } = DefaultServerId;

    public (string Subscription, string ResourceGroup, string Name) Cluster { get; set; } = ("sub-1", "rg-1", "aks-1");

    /// <summary>The cluster has local accounts: List Cluster User Credentials answers with a client certificate user.</summary>
    public bool LocalAccounts { get; set; }

    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How far the API server's clock is ahead (to prove an expired token is refused).</summary>
    public TimeSpan ApiServerClockSkew { get; set; }

    /// <summary>When set, Entra ID waits this long before answering (to prove the client's timeout is bounded).</summary>
    public TimeSpan TokenDelay { get; set; }

    public ConcurrentQueue<Request> Requests { get; } = new();

    public IEnumerable<Request> Of(string kind) => Requests.Where(r => r.Kind == kind);

    public bool ApiAccepted => Of("api").Any(r => r.Verdict.StartsWith("accepted"));

    public string Describe() => string.Join("\n", Requests.Select(r => $"{r.Kind} {r.Path}: {r.Verdict}"));

    /// <summary>The client certificate key of the local-accounts kubeconfig (it must never be written anywhere).</summary>
    public const string LocalAccountKey = "LOCAL-ACCOUNT-KEY-THAT-MUST-NOT-LEAK";

    private Task ServeAsync(HttpContext context)
    {
        if (context.Connection.LocalPort == _httpsPort) return ApiServerAsync(context);

        if (context.Request.Path.StartsWithSegments("/subscriptions")) return ResourceManagerAsync(context);

        return TokenEndpointAsync(context);
    }

    // === Microsoft Entra ID: POST /{tenant}/oauth2/v2.0/token ===

    private async Task TokenEndpointAsync(HttpContext context)
    {
        var body = await new StreamReader(context.Request.Body).ReadToEndAsync();
        var form = System.Web.HttpUtility.ParseQueryString(body);

        if (TokenDelay > TimeSpan.Zero) await Task.Delay(TokenDelay, context.RequestAborted).ContinueWith(_ => { });

        var (status, error, description, app) = Authenticate(context.Request, form);

        if (error != null)
        {
            Requests.Enqueue(new("token", context.Request.Path, body, null, $"refused: {description}"));
            await Json(context, status, new { error, error_description = $"{description}\r\nTrace ID: 00000000-0000-0000-0000-000000000000\r\nCorrelation ID: 1\r\nTimestamp: 2026-11-30 08:00:00Z", error_codes = new[] { int.Parse(description[6..description.IndexOf(':')]) } });
            return;
        }

        var resource = form["scope"][..^"/.default".Length];
        Requests.Enqueue(new("token", context.Request.Path, body, null, $"issued for {resource} to {app.ClientId}"));

        await Json(context, 200, new { token_type = "Bearer", expires_in = (int)TokenLifetime.TotalSeconds, ext_expires_in = (int)TokenLifetime.TotalSeconds, access_token = Issue(app, resource) });
    }

    private (int Status, string Error, string Description, App App) Authenticate(HttpRequest request, System.Collections.Specialized.NameValueCollection form)
    {
        var match = Regex.Match(request.Path.Value ?? string.Empty, "^/([^/]+)/oauth2/v2.0/token$");

        if (request.Method != "POST" || !match.Success) return (404, "invalid_request", "AADSTS90100: not a token endpoint.", null);

        var tenant = Uri.UnescapeDataString(match.Groups[1].Value);

        if (Apps.All(a => a.TenantId != tenant)) return (400, "invalid_request", $"AADSTS90002: Tenant '{tenant}' not found. Check to make sure you have the correct tenant ID and are signing into the correct cloud.", null);

        var app = Apps.FirstOrDefault(a => a.TenantId == tenant && a.ClientId == form["client_id"]);

        if (app == null) return (400, "unauthorized_client", $"AADSTS700016: Application with identifier '{form["client_id"]}' was not found in the directory '{tenant}'.", null);
        if (app.Disabled) return (400, "unauthorized_client", $"AADSTS7000112: Application '{app.ClientId}' is disabled.", null);
        if (form["grant_type"] != "client_credentials") return (400, "unsupported_grant_type", $"AADSTS70003: The app requested an unsupported grant type '{form["grant_type"]}'.", null);

        return CheckCredential(app, form) ?? CheckScope(app, form);
    }

    private (int, string, string, App)? CheckCredential(App app, System.Collections.Specialized.NameValueCollection form)
    {
        if (form["client_secret"] != null) return form["client_secret"] == app.Secret ? null : (401, "invalid_client", "AADSTS7000215: Invalid client secret provided. Ensure the secret being sent in the request is the client secret value, not the client secret ID.", null);

        if (form["client_assertion"] == null) return (401, "invalid_client", "AADSTS7000216: 'client_assertion', 'client_secret' or 'request' is required for the 'client_credentials' grant type.", null);
        if (form["client_assertion_type"] != "urn:ietf:params:oauth:client-assertion-type:jwt-bearer") return (400, "invalid_request", "AADSTS50027: client_assertion_type is not jwt-bearer.", null);
        if (form["client_assertion"] != app.FederatedToken) return (400, "invalid_client", "AADSTS70021: No matching federated identity record found for presented assertion.", null);
        if (Expiry(form["client_assertion"]) < DateTimeOffset.UtcNow) return (400, "invalid_client", "AADSTS700024: Client assertion is not within its valid time range.", null);

        return null;
    }

    private (int, string, string, App) CheckScope(App app, System.Collections.Specialized.NameValueCollection form)
    {
        var scope = form["scope"] ?? string.Empty;
        var resource = scope.EndsWith("/.default", StringComparison.Ordinal) ? scope[..^"/.default".Length] : null;

        if (resource != ArmResource && resource != ServerId) return (400, "invalid_resource", $"AADSTS500011: The resource principal named {resource ?? scope} was not found in the tenant named {app.TenantId}.", null);

        return (200, null, null, app);
    }

    // === Azure Resource Manager: POST .../managedClusters/{name}/listClusterUserCredential ===

    private async Task ResourceManagerAsync(HttpContext context)
    {
        var (status, code, message, app) = AuthorizeArm(context.Request);

        if (code != null)
        {
            Requests.Enqueue(new("arm", context.Request.Path + context.Request.QueryString, null, context.Request.Headers.Authorization.ToString(), $"refused: {code}"));
            await Json(context, status, new { error = new { code, message } });
            return;
        }

        Requests.Enqueue(new("arm", context.Request.Path + context.Request.QueryString, null, context.Request.Headers.Authorization.ToString(), $"listed for {app.ClientId}"));

        await Json(context, 200, new { kubeconfigs = new[] { new { name = "clusterUser", value = Convert.ToBase64String(Encoding.UTF8.GetBytes(Kubeconfig())) } } });
    }

    private (int Status, string Code, string Message, App App) AuthorizeArm(HttpRequest request)
    {
        var (claims, why) = Verify(request.Headers.Authorization.ToString(), ArmResource, TimeSpan.Zero);

        if (claims == null) return (401, "InvalidAuthenticationToken", $"The access token is invalid: {why}.", null);

        var match = Regex.Match(request.Path.Value ?? string.Empty, "^/subscriptions/([^/]+)/resourceGroups/([^/]+)/providers/Microsoft.ContainerService/managedClusters/([^/]+)/listClusterUserCredential$");

        if (request.Method != "POST" || !match.Success || request.Query["api-version"].ToString().Length == 0 || request.Query["format"] != "exec") return (400, "InvalidRequest", $"unexpected {request.Method} {request.Path}{request.QueryString}", null);

        var app = Apps.Single(a => a.ClientId == claims.Value.GetProperty("appid").GetString());

        if (match.Groups[1].Value != Cluster.Subscription) return (404, "SubscriptionNotFound", $"The subscription '{match.Groups[1].Value}' could not be found.", null);
        if (match.Groups[2].Value != Cluster.ResourceGroup) return (404, "ResourceGroupNotFound", $"Resource group '{match.Groups[2].Value}' could not be found.", null);
        if (match.Groups[3].Value != Cluster.Name) return (404, "ResourceNotFound", $"The Resource 'Microsoft.ContainerService/managedClusters/{match.Groups[3].Value}' under resource group '{Cluster.ResourceGroup}' was not found.", null);
        if (!app.MayListClusterCredentials) return (403, "AuthorizationFailed", $"The client '{app.ClientId}' with object id 'oid-{app.ClientId}' does not have authorization to perform action 'Microsoft.ContainerService/managedClusters/listClusterUserCredential/action' over scope '{request.Path}' or the scope is invalid.", null);

        return (200, null, null, app);
    }

    private string Kubeconfig()
    {
        var ca = Convert.ToBase64String(Encoding.UTF8.GetBytes(_tls.ExportCertificatePem()));
        var user = LocalAccounts
            ? $"    client-certificate-data: {Convert.ToBase64String(Encoding.UTF8.GetBytes("cert"))}\n    client-key-data: {LocalAccountKey}\n    token: local-token"
            : $"    exec:\n      apiVersion: client.authentication.k8s.io/v1beta1\n      args:\n      - get-token\n      - --environment\n      - AzurePublicCloud\n      - --server-id\n      - {ServerId}\n      - --client-id\n      - 80faf920-1908-4b52-b5ef-a8e7bedfc67a\n      - --tenant-id\n      - {Apps[0].TenantId}\n      - --login\n      - devicecode\n      command: kubelogin\n      env: null\n      installHint: kubelogin is not installed\n      provideClusterInfo: false";

        return $"apiVersion: v1\nclusters:\n- cluster:\n    certificate-authority-data: {ca}\n    server: {ApiServerUrl}\n  name: {Cluster.Name}\ncontexts:\n- context:\n    cluster: {Cluster.Name}\n    user: clusterUser_{Cluster.ResourceGroup}_{Cluster.Name}\n  name: {Cluster.Name}\ncurrent-context: {Cluster.Name}\nkind: Config\npreferences: {{}}\nusers:\n- name: clusterUser_{Cluster.ResourceGroup}_{Cluster.Name}\n  user:\n{user}\n";
    }

    // === The AKS API server ===

    private async Task ApiServerAsync(HttpContext context)
    {
        var (claims, why) = Verify(context.Request.Headers.Authorization.ToString(), ServerId, ApiServerClockSkew);
        var verdict = claims == null ? $"rejected: {why}" : $"accepted {claims.Value.GetProperty("appid").GetString()} {claims.Value.GetProperty("jti").GetString()}";

        Requests.Enqueue(new("api", context.Request.Path, null, null, verdict));

        context.Response.StatusCode = claims == null ? 401 : 200;
        context.Response.ContentType = "application/json";

        await context.Response.WriteAsync(claims == null ? $$"""{"kind":"Status","apiVersion":"v1","status":"Failure","message":"Unauthorized: {{why}}","reason":"Unauthorized","code":401}""" : """{"kind":"APIVersions","versions":["v1"],"serverAddressByClientCIDRs":[]}""");
    }

    // === JWTs this Entra ID signs and the API server / Resource Manager verify ===

    private string Issue(App app, string audience)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT", kid = "fake-entra" }));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { aud = audience, iss = $"https://sts.windows.net/{app.TenantId}/", iat = now, nbf = now, exp = now + (long)TokenLifetime.TotalSeconds, appid = app.ClientId, tid = app.TenantId, oid = $"oid-{app.ClientId}", jti = Guid.NewGuid().ToString("N") }));

        lock (_signingLock) return $"{header}.{payload}.{Base64Url(_signingKey.SignData(Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
    }

    private (JsonElement? Claims, string Why) Verify(string authorization, string audience, TimeSpan clockSkew)
    {
        if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal)) return (null, $"no bearer token ('{authorization}')");

        var parts = authorization["Bearer ".Length..].Split('.');

        if (parts.Length != 3) return (null, "not a JWT");
        bool signed;
        lock (_signingLock) signed = _signingKey.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        if (!signed) return (null, "signature not by this Entra ID");

        var claims = JsonDocument.Parse(FromBase64Url(parts[1])).RootElement;
        var now = DateTimeOffset.UtcNow + clockSkew;

        if (claims.GetProperty("aud").GetString() != audience) return (null, $"audience {claims.GetProperty("aud").GetString()} is not {audience}");
        if (DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("exp").GetInt64()) <= now) return (null, $"token expired at {DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("exp").GetInt64()):O}");
        if (claims.GetProperty("iss").GetString() != $"https://sts.windows.net/{claims.GetProperty("tid").GetString()}/") return (null, "issuer does not match the tenant");

        return (claims, null);
    }

    /// <summary>A federated token (the account's OIDC JWT) with this expiry; Entra ID compares it to the app's federated credential.</summary>
    public static string FederatedToken(DateTimeOffset expires) => $"{Base64Url(Encoding.UTF8.GetBytes("""{"alg":"RS256","typ":"JWT"}"""))}.{Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { iss = "https://token.actions.githubusercontent.com", sub = "repo:squid/deploy:environment:prod", aud = "api://AzureADTokenExchange", exp = expires.ToUnixTimeSeconds(), jti = Guid.NewGuid().ToString("N") }))}.c2lnbmF0dXJl";

    private static DateTimeOffset Expiry(string jwt) => DateTimeOffset.FromUnixTimeSeconds(JsonDocument.Parse(FromBase64Url(jwt.Split('.')[1])).RootElement.GetProperty("exp").GetInt64());

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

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
        _signingKey.Dispose();
        _tls.Dispose();
    }
}
