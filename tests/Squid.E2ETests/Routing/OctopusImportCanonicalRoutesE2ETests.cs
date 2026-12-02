using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Shouldly;
using Squid.Api.Controllers;
using Squid.Api.Routing;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: OctopusImportController's canonical routes (<c>api/v2/octopus-imports</c>, one import session per id) and the legacy routes
/// they succeed, over HTTP through the real API host (JWT and API-key authentication, MVC conventions and filters including the upload size
/// limits, the Mediator pipeline with space membership and authorization) on a TestServer over a real, isolated Postgres database, with an
/// administrator who owns space 1 and a person without a role. Archive extraction and a reachable Octopus server are outside this class: an
/// upload whose content holds no secret to check the password against creates a real session (the deepest real path); the workflow beyond
/// it is covered by the import's own tiers.
/// Sessions are owned per user and space, not narrowed by role scope; a conflict needs a session mid-import, which an empty upload never is.
/// </summary>
[Trait("Category", "E2E")]
public class OctopusImportCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<OctopusImportCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/octopus-imports";
    private const string Legacy = "/api/octopus-import";
    private const string MissingSession = "6d1f3c4e-0000-4000-8000-000000000002";

    private readonly ApiHostE2EFixture<OctopusImportCanonicalRoutesE2ETests> _fixture;

    private RoutingCaller _admin;
    private RoutingCaller _person;

    public OctopusImportCanonicalRoutesE2ETests(ApiHostE2EFixture<OctopusImportCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _admin = await IdentityTestUsers.CreateAdministratorAsync(_fixture, $"admin-{Guid.NewGuid():N}");
        _person = await IdentityTestUsers.CreatePersonAsync(_fixture, $"person-{Guid.NewGuid():N}");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt, "GET", "/status", "GET", "")]
    [InlineData(Credential.ApiKey, "GET", "/status", "GET", "")]
    [InlineData(Credential.Jwt, "GET", "/preview", "GET", "/preview")]
    [InlineData(Credential.Jwt, "POST", "/extract", "POST", "/extraction")]
    [InlineData(Credential.Jwt, "POST", "/validate", "POST", "/validation")]
    [InlineData(Credential.ApiKey, "POST", "/confirm", "POST", "/confirmation")]
    [InlineData(Credential.Jwt, "GET", "/projects", "GET", "/projects")]
    [InlineData(Credential.Jwt, "PUT", "/projects/selection", "POST", "/project-selection")]
    [InlineData(Credential.Jwt, "POST", "/history/fetch", "POST", "/history-fetch")]
    public async Task MissingSession_CanonicalAnswers404_WithTheLegacyEnvelope(Credential credential, string legacyMethod, string legacySuffix, string canonicalMethod, string canonicalSuffix)
    {
        var body = legacyMethod is "PUT" || legacySuffix == "/history/fetch" ? new { projectIds = new[] { "Projects-1" }, serverUrl = "not-a-url", apiKey = "short" } : null;

        var legacy = await _admin.SendAsync(_fixture.Client, credential, new HttpMethod(legacyMethod), $"{Legacy}/{MissingSession}{legacySuffix}", body);
        var canonical = await _admin.SendAsync(_fixture.Client, credential, new HttpMethod(canonicalMethod), $"{Base}/{MissingSession}{canonicalSuffix}", body);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(404);
        canonical.Status.ShouldBe(HttpStatusCode.NotFound, canonical.Raw);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task UploadWithoutAFile_LegacyAnswersHttp200_CanonicalAnswersHttp400_WithTheSameEnvelope(Credential credential)
    {
        var legacy = await UploadAsync(credential, $"{Legacy}/upload", file: null);
        var canonical = await UploadAsync(credential, $"{Base}/uploads", file: null);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.BadRequest);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Upload_CanonicalAnswersWhatLegacyAnswers_AndACreatedSessionHasALocationThatReadsIt(Credential credential)
    {
        var legacy = await UploadAsync(credential, $"{Legacy}/upload", "not-an-export.zip"u8.ToArray());
        var canonical = await UploadAsync(credential, $"{Base}/uploads", "not-an-export.zip"u8.ToArray());

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(200, legacy.Raw);
        WithoutSession(canonical).ShouldBe(WithoutSession(legacy));

        var sessionId = canonical.Body!["data"]!["session"]!["sessionId"]!.GetValue<string>();
        var read = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, canonical.Header("Location"));
        var readLegacy = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Legacy}/{sessionId}/status");

        canonical.Status.ShouldBe(HttpStatusCode.Created);
        canonical.Header("Location").ShouldBe($"{Base}/{sessionId}");
        read.Status.ShouldBe(HttpStatusCode.OK);
        read.Raw.ShouldBe(readLegacy.Raw);
    }

    [Fact]
    public void CanonicalUpload_CarriesExactlyTheLegacyUploadsSizeLimits()
    {
        var legacy = UploadFilters(canonical: false);
        var canonical = UploadFilters(canonical: true);

        legacy.SizeLimit.ShouldNotBeNull();
        canonical.SizeLimit.ShouldBe(legacy.SizeLimit, "the canonical upload must refuse an over-limit body exactly where the legacy upload does");
        canonical.FormLimit.ShouldBe(legacy.FormLimit);
    }

    [Theory]
    [InlineData("GET", Legacy + "/sessions", "GET", Base + "/" + MissingSession)]
    [InlineData("POST", Legacy + "/history/probe", "POST", Base + "/server-probes")]
    public async Task PermissionDenied_CanonicalAnswersHttp403_WhereLegacyAnswersHttp200(string legacyMethod, string legacyPath, string canonicalMethod, string canonicalPath)
    {
        var body = legacyMethod == "POST" ? new { serverUrl = "not-a-url", apiKey = "short" } : null;

        var legacy = await _person.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(legacyMethod), legacyPath, body, spaceId: null);
        var canonical = await _person.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(canonicalMethod), canonicalPath, body, spaceId: null);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden, canonical.Raw);
        canonical.Code.ShouldBe(403);
        canonical.Body!["missingPermission"]!.GetValue<string>().ShouldBe("ProjectCreate");
    }

    [Theory]
    [InlineData("GET", "/status", "</api/v2/octopus-imports/" + MissingSession + ">")]
    [InlineData("GET", "/preview", "</api/v2/octopus-imports/" + MissingSession + "/preview>")]
    [InlineData("POST", "/extract", "</api/v2/octopus-imports/" + MissingSession + "/extraction>")]
    [InlineData("PUT", "/projects/selection", "</api/v2/octopus-imports/" + MissingSession + "/project-selection>")]
    public async Task LegacyRoutes_AdvertiseTheirCanonicalSuccessor(string method, string suffix, string link)
    {
        var answer = await _admin.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), $"{Legacy}/{MissingSession}{suffix}", method == "PUT" ? new { projectIds = new[] { "Projects-1" } } : null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBe("@1796169600");
        answer.Header("Link").ShouldBe($"{link}; rel=\"successor-version\"");
    }

    [Theory]
    [InlineData("GET", Legacy + "/sessions")]
    [InlineData("POST", Legacy + "/history/projects")]
    public async Task LegacyOnlyRoutes_AdvertiseNoSuccessor(string method, string path)
    {
        var answer = await _admin.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), path, method == "POST" ? new { serverUrl = "", apiKey = "" } : null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBeNull();
    }

    private async Task<RoutingAnswer> UploadAsync(Credential credential, string path, byte[] file)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        using var form = new MultipartFormDataContent();

        if (file != null) form.Add(new ByteArrayContent(file) { Headers = { ContentType = new MediaTypeHeaderValue("application/zip") } }, "file", "export.zip");

        form.Add(new StringContent("1"), "spaceId");
        form.Add(new StringContent("e2e-export-password"), "password");
        request.Content = form;
        request.Headers.Add("X-Space-Id", "1");

        if (credential == Credential.Jwt) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _admin.Jwt);
        else request.Headers.Add("X-API-KEY", _admin.ApiKey);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new RoutingAnswer(response.StatusCode, raw, JsonNode.Parse(raw), response.Headers);
    }

    // Two uploads create two sessions: everything but the session's own identity and timestamps must agree.
    private static string WithoutSession(RoutingAnswer answer)
    {
        var clone = answer.Body!.DeepClone().AsObject();

        clone.Remove("code");
        clone.Remove("msg");
        clone["data"]?.AsObject().Remove("session");

        return clone.ToJsonString();
    }

    private (long? SizeLimit, long? FormLimit) UploadFilters(bool canonical)
    {
        var endpoint = _fixture.ControllerEndpoints().Single(e => e.Metadata.GetMetadata<ControllerActionDescriptor>().MethodInfo.Name == nameof(OctopusImportController.UploadAsync) && (e.Metadata.GetMetadata<CanonicalRouteMetadata>() != null) == canonical);
        var filters = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>().FilterDescriptors.Select(f => f.Filter).ToList();

        return (filters.OfType<RequestSizeLimitAttribute>().SingleOrDefault() is { } size ? ((Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata)size).MaxRequestBodySize : null, filters.OfType<RequestFormLimitsAttribute>().SingleOrDefault()?.MultipartBodyLengthLimit);
    }
}
