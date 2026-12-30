using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Shouldly;
using Squid.Api;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Constants;
using Xunit;

namespace Squid.E2ETests.Authentication;

/// <summary>
/// High fidelity: real API host pipeline (Program host builder + Startup: authentication, authorization, MVC, SPA files, Hangfire dashboard)
/// on a TestServer over a real, isolated Postgres database and real Redis (the API-key handler's cache). Every controller action is taken
/// from the hosted app's route table, so a new controller or action is covered without editing this class.
/// </summary>
[Trait("Category", "E2E")]
public class ApiAuthenticationE2ETests : IClassFixture<ApiHostE2EFixture<ApiAuthenticationE2ETests>>
{
    private const string ApiKeyHeader = "X-API-KEY";

    // One entry per line, keep sorted (ordinal): branches that add or remove different entries then merge cleanly.
    private static readonly string[] ExpectedAnonymousEndpoints =
    [
        "GET api/setup/status",
        "POST api/v2/mfa-challenges/enrollment/confirm",
        "POST api/v2/mfa-challenges/enrollment/start",
        "POST api/v2/mfa-challenges/password/complete",
        "POST api/v2/mfa-challenges/verify",
        "POST auth/login",
    ];

    private readonly ApiHostE2EFixture<ApiAuthenticationE2ETests> _fixture;

    public ApiAuthenticationE2ETests(ApiHostE2EFixture<ApiAuthenticationE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public enum Credential
    {
        None,
        Jwt,
        ApiKey,
        DisabledApiKey,
        UnknownApiKey
    }

    public static TheoryData<string> Controllers => new(ControllerTypeNames());

    public static TheoryData<string, Credential> ControllerCredentials()
    {
        var data = new TheoryData<string, Credential>();

        foreach (var controller in ControllerTypeNames())
        foreach (var credential in Enum.GetValues<Credential>())
            data.Add(controller, credential);

        return data;
    }

    [Fact]
    public void RouteTable_CoversEveryControllerInTheApiAssembly()
    {
        var hosted = _fixture.ControllerEndpoints().Select(ControllerTypeName).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToArray();

        hosted.ShouldBe(ControllerTypeNames(), customMessage: "every controller type in Squid.Api must be routed by the hosted app, otherwise the theories below miss it");
    }

    [Fact]
    public void AnonymousEndpoints_AreExactlyThePinnedList()
    {
        var anonymous = _fixture.ControllerEndpoints().Where(IsAnonymous).Select(Describe).OrderBy(d => d, StringComparer.Ordinal).ToArray();

        anonymous.ShouldBe(ExpectedAnonymousEndpoints, customMessage: "adding or removing an [AllowAnonymous] endpoint is a security decision: update the pinned list deliberately");
    }

    [Fact]
    public void ExpectedAnonymousEndpoints_IsSortedWithoutDuplicates()
    {
        ExpectedAnonymousEndpoints.ShouldBe(ExpectedAnonymousEndpoints.Distinct().OrderBy(n => n, StringComparer.Ordinal).ToArray(), customMessage: "one entry per line, sorted ordinally, so parallel migrations merge cleanly");
    }

    [Theory]
    [MemberData(nameof(Controllers))]
    public async Task EveryAction_RejectsRequestWithoutCredentials(string controller)
    {
        var accepted = new List<string>();

        foreach (var endpoint in ProtectedEndpointsOf(controller))
        {
            var response = await _fixture.Client.SendAsync(BuildRequest(endpoint, Credential.None));

            if (response.StatusCode != HttpStatusCode.Unauthorized) accepted.Add($"{Describe(endpoint)} → {(int)response.StatusCode}");
        }

        accepted.ShouldBeEmpty("these actions answered an anonymous request without 401");
    }

    [Theory]
    [MemberData(nameof(Controllers))]
    public async Task EveryAction_PolicyAcceptsBothJwtAndApiKey(string controller)
    {
        var missing = new List<string>();

        foreach (var endpoint in ProtectedEndpointsOf(controller))
        {
            var policy = await _fixture.ResolveEffectivePolicyAsync(endpoint);

            if (!AcceptsBothSchemes(policy)) missing.Add($"{Describe(endpoint)} → [{string.Join(", ", policy.AuthenticationSchemes)}]");
        }

        missing.ShouldBeEmpty("these actions' effective authorization policy does not name both the JwtBearer and ApiKey schemes");
    }

    [Theory]
    [MemberData(nameof(ControllerCredentials))]
    public async Task ProbeAction_AuthenticatesOnlyValidCredentials(string controller, Credential credential)
    {
        var probe = SelectProbe(controller);
        var expectAuthenticated = IsAnonymous(probe) || credential is Credential.Jwt or Credential.ApiKey;

        var response = await _fixture.Client.SendAsync(BuildRequest(probe, credential));
        var body = await response.Content.ReadAsStringAsync();

        var passedAuthGate = IsAuthenticated(response, body) || (IsAnonymous(probe) && IsDomainChallengeRejection(response, body));

        passedAuthGate.ShouldBe(expectAuthenticated, customMessage: $"{Describe(probe)} with {credential}: HTTP {(int)response.StatusCode}, body: {Truncate(body)}");
    }

    [Theory]
    [InlineData("/", ApiHostE2EFixture<ApiAuthenticationE2ETests>.SpaIndexMarker)]
    [InlineData("/projects/42", ApiHostE2EFixture<ApiAuthenticationE2ETests>.SpaIndexMarker)]
    [InlineData("/" + ApiHostE2EFixture<ApiAuthenticationE2ETests>.SpaAssetPath, ApiHostE2EFixture<ApiAuthenticationE2ETests>.SpaIndexMarker)]
    [InlineData("/api/setup/status", "required")]
    public async Task AnonymousSurface_ServesWithoutCredentials(string path, string expectedBodyFragment)
    {
        var response = await _fixture.Client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, customMessage: $"GET {path} must load without credentials (the bundled web UI and its setup check run before login)");
        body.ShouldContain(expectedBodyFragment, Case.Insensitive);
    }

    [Theory]
    [InlineData("/hangfire")]
    [InlineData("/api/no-such-endpoint")]
    public async Task NonControllerServerPaths_RejectRequestWithoutCredentials(string path)
    {
        var response = await _fixture.Client.GetAsync(path);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, customMessage: $"GET {path} reaches the authorization fallback policy and must stay authenticated");
    }

    private static string[] ControllerTypeNames() => typeof(Startup).Assembly.GetTypes().Where(IsController).Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    private static bool IsController(Type type) => type.IsClass && type.IsPublic && !type.IsAbstract && typeof(ControllerBase).IsAssignableFrom(type);

    private static string ControllerTypeName(Endpoint endpoint) => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>().ControllerTypeInfo.Name;

    private static bool IsAnonymous(Endpoint endpoint) => endpoint.Metadata.GetMetadata<IAllowAnonymous>() != null;

    private static string HttpMethodOf(Endpoint endpoint) => endpoint.Metadata.GetMetadata<HttpMethodMetadata>().HttpMethods.Single();

    private static string Describe(RouteEndpoint endpoint) => $"{HttpMethodOf(endpoint)} {endpoint.RoutePattern.RawText}";

    private static bool AcceptsBothSchemes(AuthorizationPolicy policy) => policy.AuthenticationSchemes.Contains(JwtBearerDefaults.AuthenticationScheme) && policy.AuthenticationSchemes.Contains(AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);

    private IEnumerable<RouteEndpoint> EndpointsOf(string controller) => _fixture.ControllerEndpoints().Where(e => ControllerTypeName(e) == controller);

    private IEnumerable<RouteEndpoint> ProtectedEndpointsOf(string controller) => EndpointsOf(controller).Where(e => !IsAnonymous(e));

    private RouteEndpoint SelectProbe(string controller) => EndpointsOf(controller).OrderBy(ProbeRank).ThenBy(e => e.RoutePattern.RawText, StringComparer.Ordinal).First();

    /// <summary>Prefers a protected, parameterless list GET; falls back to other GETs, then to a POST with an empty JSON body.</summary>
    private static int ProbeRank(RouteEndpoint endpoint)
    {
        var anonymous = IsAnonymous(endpoint) ? 8 : 0;
        var notGet = HttpMethodOf(endpoint) == HttpMethods.Get ? 0 : 4;
        var hasParameters = endpoint.RoutePattern.Parameters.Count == 0 ? 0 : 2;
        var notList = endpoint.RoutePattern.RawText?.EndsWith("/list", StringComparison.Ordinal) == true ? 0 : 1;

        return anonymous + notGet + hasParameters + notList;
    }

    private HttpRequestMessage BuildRequest(RouteEndpoint endpoint, Credential credential)
    {
        var method = HttpMethodOf(endpoint);
        var request = new HttpRequestMessage(new HttpMethod(method), SamplePath(endpoint.RoutePattern));

        if (method != HttpMethods.Get) request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

        ApplyCredential(request, credential);

        return request;
    }

    private void ApplyCredential(HttpRequestMessage request, Credential credential)
    {
        var credentials = _fixture.Credentials;

        switch (credential)
        {
            case Credential.Jwt:
                request.Headers.Authorization = new AuthenticationHeaderValue(JwtBearerDefaults.AuthenticationScheme, credentials.Jwt);
                break;
            case Credential.ApiKey:
                request.Headers.Add(ApiKeyHeader, credentials.ApiKey);
                break;
            case Credential.DisabledApiKey:
                request.Headers.Add(ApiKeyHeader, credentials.DisabledApiKey);
                break;
            case Credential.UnknownApiKey:
                request.Headers.Add(ApiKeyHeader, credentials.UnknownApiKey);
                break;
        }
    }

    private static string SamplePath(RoutePattern pattern) => "/" + string.Join("/", pattern.PathSegments.Select(s => string.Concat(s.Parts.Select(SamplePart))));

    private static string SamplePart(RoutePatternPart part) => part switch
    {
        RoutePatternLiteralPart literal => literal.Content,
        RoutePatternSeparatorPart separator => separator.Content,
        RoutePatternParameterPart parameter => SampleParameterValue(parameter),
        _ => throw new NotSupportedException($"Unexpected route pattern part {part.GetType().Name}")
    };

    private static string SampleParameterValue(RoutePatternParameterPart parameter) => parameter.ParameterPolicies.Any(p => p.Content == "guid") ? Guid.Empty.ToString() : "1";

    /// <summary>Handled errors come back as HTTP 200 with a <c>{code,msg,data}</c> envelope, so a 401 can hide in the body as well as in the status.</summary>
    private static bool IsAuthenticated(HttpResponseMessage response, string body) => response.StatusCode != HttpStatusCode.Unauthorized && !EnvelopeSaysUnauthorized(body);

    /// <summary>An anonymous MFA challenge endpoint bypasses the HTTP auth gate and validates its own opaque challenge token, answering a domain 401 with <c>errorKind: "MfaChallengeInvalid"</c> and no <c>WWW-Authenticate</c> header.</summary>
    private static bool IsDomainChallengeRejection(HttpResponseMessage response, string body)
    {
        if (response.Headers.WwwAuthenticate.Count > 0 || string.IsNullOrWhiteSpace(body) || body.TrimStart()[0] != '{') return false;

        using var document = JsonDocument.Parse(body);

        return document.RootElement.TryGetProperty("errorKind", out var errorKind) && string.Equals(errorKind.GetString(), "MfaChallengeInvalid", StringComparison.Ordinal);
    }

    private static bool EnvelopeSaysUnauthorized(string body)
    {
        if (string.IsNullOrWhiteSpace(body) || body.TrimStart()[0] != '{') return false;

        using var document = JsonDocument.Parse(body);

        if (!document.RootElement.TryGetProperty("code", out var code)) return false;

        return code.ValueKind == JsonValueKind.Number ? code.GetInt32() == 401 : string.Equals(code.GetString(), nameof(HttpStatusCode.Unauthorized), StringComparison.OrdinalIgnoreCase);
    }

    private static string Truncate(string body) => body.Length <= 300 ? body : body[..300];
}
