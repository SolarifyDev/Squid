using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Shouldly;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: ServerConfigurationController's canonical route and the legacy route it succeeds, over HTTP through the real API host (JWT
/// and API-key authentication, MVC conventions and filters, the Mediator pipeline) on a TestServer over a real, isolated Postgres database, read
/// by an administrator and by a person holding no role. The server's connection details belong to no space, project or environment and need no
/// permission, so there is no space isolation, scoped list, denial, missing resource or conflict to prove.
/// </summary>
[Trait("Category", "E2E")]
public class ServerConfigurationCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<ServerConfigurationCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/server-settings";
    private const string Legacy = "/api/server-configuration";
    private const string DeprecationSince20261202 = "@1796169600";

    private readonly ApiHostE2EFixture<ServerConfigurationCanonicalRoutesE2ETests> _fixture;

    private RoutingCaller _admin;
    private RoutingCaller _person;

    public ServerConfigurationCanonicalRoutesE2ETests(ApiHostE2EFixture<ServerConfigurationCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _admin = await IdentityTestUsers.CreateAdministratorAsync(_fixture, UniqueName("admin"));
        _person = await IdentityTestUsers.CreatePersonAsync(_fixture, UniqueName("person"));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt, true)]
    [InlineData(Credential.ApiKey, true)]
    [InlineData(Credential.Jwt, false)]
    [InlineData(Credential.ApiKey, false)]
    public async Task Canonical_AnswersTheLegacyBodyAsItsData(Credential credential, bool administrator)
    {
        var caller = administrator ? _admin : _person;

        var legacy = await caller.SendAsync(_fixture.Client, credential, HttpMethod.Get, Legacy, spaceId: null);
        var canonical = await caller.SendAsync(_fixture.Client, credential, HttpMethod.Get, Base, spaceId: null);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Code.ShouldBe(200);
        canonical.Data!.ToJsonString().ShouldBe(legacy.Body!.ToJsonString());
        canonical.Data!["serverThumbprint"]!.GetValue<string>().ShouldNotBeNullOrEmpty();
    }

    [Theory]
    [InlineData(Legacy)]
    [InlineData(Base)]
    public async Task AnonymousCaller_Answers401(string path)
    {
        using var response = await _fixture.Client.GetAsync(path);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(Legacy, true)]
    [InlineData(Base, false)]
    public async Task OnlyTheLegacyRoute_AdvertisesDeprecationAndItsSuccessor(string path, bool legacy)
    {
        var answer = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, path, spaceId: null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBe(legacy ? DeprecationSince20261202 : null);
        answer.Header("Link").ShouldBe(legacy ? $"<{Base}>; rel=\"successor-version\"" : null);
    }

    [Fact]
    public async Task Legacy_AnswersTheBareObject_CanonicalTheEnvelope()
    {
        var legacy = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Legacy, spaceId: null);
        var canonical = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Base, spaceId: null);

        legacy.Body!.AsObject().Select(p => p.Key).ShouldBe(["serverUrl", "commsUrl", "serverThumbprint", "pollingEnabled", "pollingPort"]);
        canonical.Body!.AsObject().ContainsKey("data").ShouldBeTrue();
        canonical.Body!["msg"]!.GetValue<string>().ShouldBe("Success");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task CertificateRotation_AnAdministrator_SeesTheStatus_WithNoRotationInProgress(Credential credential)
    {
        var answer = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/certificate-rotation", spaceId: null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Data!["nextThumbprint"].ShouldBeNull("no SelfCert:Next is configured in the test host");
        answer.Data!["readyToPromote"]!.GetValue<bool>().ShouldBeFalse();
        answer.Data!["machines"]!.AsArray().ShouldNotBeNull();
    }

    [Fact]
    public async Task CertificateRotation_APersonWithNoRole_IsDenied()
    {
        var answer = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/certificate-rotation", spaceId: null);

        answer.Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task CertificateRotation_AnAnonymousCaller_Answers401()
    {
        using var response = await _fixture.Client.GetAsync($"{Base}/certificate-rotation");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private static string UniqueName(string prefix) => $"{prefix}-{Guid.NewGuid():N}";
}
