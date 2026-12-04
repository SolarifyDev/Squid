using System.Net;
using Microsoft.AspNetCore.Routing;
using Shouldly;
using Squid.Api.Routing;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the canonical registration routes of MachineController over HTTP through the real API host (Program host builder + Startup:
/// JWT and API-key authentication, MVC conventions and filters, the Mediator pipeline with space membership, authorization and validation) on
/// a TestServer over a real, isolated Postgres database, against their legacy twins. Each canonical route answers the same envelope its legacy
/// route answers, with the real status (200/400/403); a registration creates the target; and the legacy twins stay legacy routes with no
/// successor (no deprecation headers), since agents in the field call them. The install scripts get no canonical route at all.
/// </summary>
[Trait("Category", "E2E")]
public class MachineConnectionCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<MachineConnectionCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private readonly ApiHostE2EFixture<MachineConnectionCanonicalRoutesE2ETests> _fixture;

    private InfrastructureApi _owner;
    private InfrastructureApi _viewer;

    public MachineConnectionCanonicalRoutesE2ETests(ApiHostE2EFixture<MachineConnectionCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = new InfrastructureApi(_fixture.Client, await InfrastructureTestUsers.CreateAsync(_fixture, BuiltInRoles.SpaceOwner, 1));
        _viewer = new InfrastructureApi(_fixture.Client, await InfrastructureTestUsers.CreateAsync(_fixture, BuiltInRoles.ProjectViewer, 1));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public static TheoryData<string, string> Twins => new()
    {
        { "/api/machines/register/kubernetes-agent", "/api/v2/machines/registrations/kubernetes-agent" },
        { "/api/machines/register/kubernetes-api", "/api/v2/machines/registrations/kubernetes-api" },
        { "/api/machines/register/openclaw", "/api/v2/machines/registrations/openclaw" },
        { "/api/machines/register/ssh", "/api/v2/machines/registrations/ssh" },
        { "/api/machines/register/tentacle-polling", "/api/v2/machines/registrations/tentacle-polling" },
        { "/api/machines/register/tentacle-listening", "/api/v2/machines/registrations/tentacle-listening" },
    };

    [Theory]
    [MemberData(nameof(Twins))]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswersHttp403_WithTheSameEnvelope(string legacyPath, string canonicalPath)
    {
        var body = new { spaceId = 1, machineName = "denied", agentName = "denied" };

        var legacy = await _viewer.SendAsync("POST", legacyPath, body);
        var canonical = await _viewer.SendAsync("POST", canonicalPath, body);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(403);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("/api/machines/register/tentacle-polling", "/api/v2/machines/registrations/tentacle-polling")]
    [InlineData("/api/machines/register/kubernetes-api", "/api/v2/machines/registrations/kubernetes-api")]
    public async Task InvalidRegistration_LegacyAnswersHttp200_CanonicalAnswersHttp400_WithTheSameEnvelope(string legacyPath, string canonicalPath)
    {
        var legacy = await _owner.SendAsync("POST", legacyPath, new { spaceId = 1 });
        var canonical = await _owner.SendAsync("POST", canonicalPath, new { spaceId = 1 });

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(400);
        canonical.Status.ShouldBe(HttpStatusCode.BadRequest);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Registration_OnTheCanonicalRoute_CreatesTheTarget_WithJwtOrApiKey(bool useApiKey)
    {
        var api = useApiKey ? _owner.WithApiKey() : _owner;
        var name = $"listening-{Guid.NewGuid():N}";

        var canonical = await api.SendAsync("POST", "/api/v2/machines/registrations/tentacle-listening", new { machineName = name, spaceId = 1, roles = "web", uri = $"https://{name}.example:10933/", thumbprint = $"THUMB-{Guid.NewGuid():N}" });
        var machineId = canonical.Data!["machineId"]!.GetValue<int>();
        var read = await api.SendAsync("GET", $"/api/v2/machines/{machineId}");

        canonical.Status.ShouldBe(HttpStatusCode.OK, canonical.Raw);
        canonical.Data["serverThumbprint"]!.GetValue<string>().ShouldNotBeNullOrEmpty();
        read.Data!["name"]!.GetValue<string>().ShouldBe(name);
    }

    [Fact]
    public void LegacyTwins_StayLegacyRoutesWithoutASuccessor_TheCanonicalRoutesAreCanonical()
    {
        var endpoints = _fixture.ControllerEndpoints().ToDictionary(e => $"{e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}");

        foreach (var (legacy, canonical) in Twins.Select(t => ((string)t[0], (string)t[1])))
        {
            endpoints[$"POST {legacy.TrimStart('/')}"].Metadata.GetMetadata<LegacyRouteMetadata>().ShouldBeNull($"{legacy} is called by agents in the field and must never answer with deprecation headers");
            endpoints[$"POST {canonical.TrimStart('/')}"].Metadata.GetMetadata<CanonicalRouteMetadata>().ShouldNotBeNull(canonical);
        }

        endpoints.Keys.ShouldNotContain(k => k.Contains("install-script", StringComparison.Ordinal) && k.Contains(CanonicalRoutesAttribute.Prefix, StringComparison.Ordinal), "an install script hands out the shared bootstrap key: it has no canonical route an agent could plan");
    }
}
