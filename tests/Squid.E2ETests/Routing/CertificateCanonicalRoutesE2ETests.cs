using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Shouldly;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Certificates;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: CertificateController's legacy and canonical routes over HTTP through the real API host (authentication by JWT and by API
/// key, MVC conventions and filters, the Mediator pipeline with space membership, authorization and validation) on a TestServer over a real,
/// isolated Postgres database with at-rest encryption of certificate data. A fixed certificate is imported so answers are reproducible.
/// Covers create with 201 and a resolving Location, the replacement as its own route, same bodies on corresponding routes, real statuses
/// (201/403/404) against legacy HTTP 200, route ids a body or query cannot redirect, responses that never carry the certificate data or its
/// password, two-space list isolation, and the deprecation headers of legacy routes with a successor.
/// </summary>
[Trait("Category", "E2E")]
public class CertificateCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<CertificateCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const int SpaceId = 1;
    private const int Missing = 987654;
    private const string Password = "certificate-e2e-password";
    private const string DeprecationSince20261201 = "@1796083200";
    private const string Pem = CertificateLegacyResponsesPinnedE2ETests.PinnedCertificatePem;

    private readonly ApiHostE2EFixture<CertificateCanonicalRoutesE2ETests> _fixture;

    private InfrastructureApi _owner;
    private InfrastructureApi _viewer;

    public CertificateCanonicalRoutesE2ETests(ApiHostE2EFixture<CertificateCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = new InfrastructureApi(_fixture.Client, await InfrastructureTestUsers.CreateAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceId));
        _viewer = new InfrastructureApi(_fixture.Client, await InfrastructureTestUsers.CreateAsync(_fixture, BuiltInRoles.ProjectViewer, SpaceId));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_Answers201_WithALocationThatReadsTheCertificate_AndNoSecret(bool useApiKey)
    {
        var api = useApiKey ? _owner.WithApiKey() : _owner;

        var created = await api.SendAsync("POST", "/api/v2/certificates", CertificateBody(UniqueName()));
        var location = created.Headers.Location?.ToString();
        var read = await api.SendAsync("GET", location!);

        created.Status.ShouldBe(HttpStatusCode.Created);
        location.ShouldBe($"/api/v2/certificates/{created.Data["certificate"]!["id"]}");
        read.Status.ShouldBe(HttpStatusCode.OK);
        read.Data!.ToJsonString().ShouldBe(created.Data["certificate"]!.ToJsonString());
        read.Data["passwordHasValue"]!.GetValue<bool>().ShouldBeTrue();
        created.Raw.ShouldNotContain(Password);
        read.Raw.ShouldNotContain(Password);
        read.Raw.ShouldNotContain(Pem[..40]);
    }

    // The older route shows the library's words after Squid's, the canonical one leaves them to the log.
    [Fact]
    public async Task AWrongPassword_SaysToCheckIt_OnBothRoutes()
    {
        const string said = "The file could not be read as a certificate. Check the file and its password.";
        var body = new { spaceId = SpaceId, name = UniqueName(), certificateData = Pfx("right"), password = "wrong" };

        var canonical = await _owner.SendAsync("POST", "/api/v2/certificates", body);
        var legacy = await _owner.SendAsync("POST", "/api/certificates/create", body);

        canonical.Status.ShouldBe(HttpStatusCode.InternalServerError);
        System.Text.Json.Nodes.JsonNode.Parse(canonical.Raw)!["msg"]!.GetValue<string>().ShouldBe(said);
        System.Text.Json.Nodes.JsonNode.Parse(legacy.Raw)!["msg"]!.GetValue<string>().ShouldStartWith($"{said} → ");
    }

    private static string Pfx(string password)
    {
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=e2e", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));

        return Convert.ToBase64String(certificate.Export(X509ContentType.Pfx, password));
    }

    [Fact]
    public async Task Create_LegacyAndCanonical_AnswerTheSameEnvelope_ApartFromTheCreatedCertificateAndTheStatus()
    {
        var legacy = await _owner.SendAsync("POST", "/api/certificates/create", CertificateBody("same-shape"));
        var canonical = await _owner.SendAsync("POST", "/api/v2/certificates", CertificateBody("same-shape"));

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Created);
        WithoutId(canonical).ShouldBe(WithoutId(legacy).Replace("\"code\":200", "\"code\":201"));
    }

    [Fact]
    public async Task List_CanonicalPagesTheSameCertificatesTheLegacyListShows()
    {
        await CreateAsync();
        await CreateAsync();

        var legacy = await _owner.SendAsync("GET", "/api/certificates/list?pageIndex=1&pageSize=500");
        var canonical = await _owner.SendAsync("GET", "/api/v2/certificates?take=500");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data["items"]!.AsArray().Select(c => c!.ToJsonString()).ShouldBe(legacy.Data["certificates"]!.AsArray().OrderBy(c => c!["name"]!.GetValue<string>(), StringComparer.Ordinal).ThenBy(c => c!["id"]!.GetValue<int>()).Select(c => c!.ToJsonString()));
        canonical.Data["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data["count"]!.GetValue<int>());
    }

    [Fact]
    public async Task Get_IsNotFound_ForAMissingCertificateOrOneOfAnotherSpace()
    {
        var foreign = await CreateInSpaceAsync(await SpaceIsolation.CreateSpaceAsync(_fixture));

        (await _owner.SendAsync("GET", $"/api/v2/certificates/{Missing}")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await _owner.SendAsync("GET", $"/api/v2/certificates/{foreign}")).Status.ShouldBe(HttpStatusCode.NotFound, "a certificate of another space is not found in this one");
    }

    [Fact]
    public async Task Update_TheRouteIdWins_OverTheIdInTheBody()
    {
        var target = await CreateAsync();
        var bystander = await CreateAsync();

        var response = await _owner.SendAsync("PUT", $"/api/v2/certificates/{target}", new { id = bystander, spaceId = SpaceId, name = "renamed", notes = "renamed" });

        response.Status.ShouldBe(HttpStatusCode.OK);
        (await _owner.SendAsync("GET", $"/api/v2/certificates/{target}")).Data["name"]!.GetValue<string>().ShouldBe("renamed");
        (await _owner.SendAsync("GET", $"/api/v2/certificates/{bystander}")).Data["name"]!.GetValue<string>().ShouldNotBe("renamed", "an id in the body must never redirect a canonical update");
    }

    [Fact]
    public async Task Replacement_ArchivesTheCertificateTheRouteNames_AndAnswersTheNewOne()
    {
        var target = await CreateAsync();
        var bystander = await CreateAsync();

        var response = await _owner.SendAsync("PUT", $"/api/v2/certificates/{target}/replacement", new { id = bystander, spaceId = SpaceId, certificateData = Pem });
        var archived = await _owner.SendAsync("GET", $"/api/v2/certificates/{target}");

        response.Status.ShouldBe(HttpStatusCode.OK);
        archived.Data["replacedBy"]!.GetValue<int>().ShouldBe(response.Data["certificate"]!["id"]!.GetValue<int>());
        (await _owner.SendAsync("GET", $"/api/v2/certificates/{bystander}")).Data["replacedBy"].ShouldBeNull("an id in the body must never redirect a canonical replacement");
    }

    [Theory]
    [InlineData("POST", "/api/certificates/update", "{\"id\":987654,\"spaceId\":1,\"name\":\"missing\"}", "PUT", "/api/v2/certificates/987654", "{\"spaceId\":1,\"name\":\"missing\"}")]
    [InlineData("POST", "/api/certificates/replace", "{\"id\":987654,\"spaceId\":1,\"certificateData\":\"x\"}", "PUT", "/api/v2/certificates/987654/replacement", "{\"spaceId\":1,\"certificateData\":\"x\"}")]
    public async Task MissingCertificate_LegacyAnswersHttp200WithCode500_CanonicalAnswersHttp404(string legacyMethod, string legacyPath, string legacyBody, string canonicalMethod, string canonicalPath, string canonicalBody)
    {
        var legacy = await _owner.SendAsync(legacyMethod, legacyPath, legacyBody);
        var canonical = await _owner.SendAsync(canonicalMethod, canonicalPath, canonicalBody);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(500, "the legacy route keeps the code it always answered");
        canonical.Status.ShouldBe(HttpStatusCode.NotFound);
        canonical.Body["msg"]!.GetValue<string>().ShouldBe(legacy.Body["msg"]!.GetValue<string>());
    }

    [Fact]
    public async Task Delete_OfAnUnknownId_IsNotFound_AndTheRouteIdWinsOverQueryAndBody()
    {
        var target = await CreateAsync();
        var bystander = await CreateAsync();

        var unknown = await _owner.SendAsync("DELETE", $"/api/v2/certificates/{Missing}");
        var deleted = await _owner.SendAsync("DELETE", $"/api/v2/certificates/{target}?ids={bystander}", new { ids = new[] { bystander } });

        unknown.Status.ShouldBe(HttpStatusCode.NotFound);
        deleted.Status.ShouldBe(HttpStatusCode.OK);
        (await _owner.SendAsync("GET", $"/api/v2/certificates/{target}")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await _owner.SendAsync("GET", $"/api/v2/certificates/{bystander}")).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("POST", "/api/certificates/create", "POST", "/api/v2/certificates")]
    [InlineData("POST", "/api/certificates/delete", "DELETE", "/api/v2/certificates/987654")]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswersHttp403_WithTheSameEnvelope(string legacyMethod, string legacyPath, string canonicalMethod, string canonicalPath)
    {
        object body = legacyPath.EndsWith("create") ? CertificateBody("denied") : new { ids = new[] { Missing } };

        var legacy = await _viewer.SendAsync(legacyMethod, legacyPath, body);
        var canonical = await _viewer.SendAsync(canonicalMethod, canonicalPath, canonicalMethod == "DELETE" ? null : body);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(403);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("GET", "/api/certificates/list", null, "/api/v2/certificates")]
    [InlineData("POST", "/api/certificates/replace", "{\"id\":987654,\"spaceId\":1,\"certificateData\":\"x\"}", "/api/v2/certificates")]
    public async Task LegacyRoutes_AdvertiseDeprecationAndTheirSuccessor(string method, string path, string body, string successorPath)
    {
        var legacy = await _owner.SendAsync(method, path, body);

        legacy.Header("Deprecation").ShouldBe(DeprecationSince20261201);
        legacy.Header("Link").ShouldBe($"<{successorPath}>; rel=\"successor-version\"");
    }

    [Fact]
    public async Task CanonicalList_ShowsOnlyTheRequestSpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var jwt = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceId, spaceB);

        var violations = await SpaceIsolation.ViolationsAsync(_fixture.Client, jwt, new SpaceScopedList("/api/v2/certificates", CreateInSpaceAsync), (SpaceId, spaceB));

        violations.ShouldBeEmpty();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static string UniqueName() => $"certificate-e2e-{Guid.NewGuid():N}";

    private static object CertificateBody(string name) => new { spaceId = SpaceId, name, notes = "e2e", certificateData = Pem, password = Password };

    private static string WithoutId(InfrastructureAnswer answer)
    {
        var clone = answer.Body.DeepClone();

        clone["data"]!["certificate"]!.AsObject().Remove("id");

        return clone.ToJsonString();
    }

    private async Task<int> CreateAsync() => (await _owner.SendAsync("POST", "/api/v2/certificates", CertificateBody(UniqueName()))).Data["certificate"]!["id"]!.GetValue<int>();

    private async Task<int> CreateInSpaceAsync(int spaceId)
    {
        var certificate = new Certificate { Name = UniqueName(), SpaceId = spaceId, Thumbprint = Guid.NewGuid().ToString("N"), CertificateData = "data", Password = "secret" };

        await _fixture.Run<ICertificateDataProvider>(provider => provider.AddCertificateAsync(certificate));

        return certificate.Id;
    }
}
