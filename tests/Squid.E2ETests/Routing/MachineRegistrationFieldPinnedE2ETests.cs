using System.Net;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Settings.SelfCert;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Constants;
using Xunit;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the production API host on a TestServer over a real, isolated Postgres database. Registrations sent exactly as the
/// field sends them answer byte for byte what main answered: a Tentacle (polling, listening) or Kubernetes agent posting the body its
/// registrar builds with the install-script bootstrap key — first registration, and re-registration of a machine whose stored environments
/// already span two spaces — and SSH, OpenClaw and Kubernetes API registrations naming an environment id (and an account id) that matches
/// nothing, which main stores as given. Only the machine id and the server thumbprint vary per run; both are read independently and put
/// into the pinned answer.
/// </summary>
[Trait("Category", "E2E")]
public class MachineRegistrationFieldPinnedE2ETests : IClassFixture<ApiHostE2EFixture<MachineRegistrationFieldPinnedE2ETests>>, IAsyncLifetime
{
    private const int SpaceId = 1;
    private const int Missing = 987654;
    private const string Envelope = ""","msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""";

    private static readonly JsonSerializerOptions RegistrarJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    public enum Agent { Polling, Listening, KubernetesAgent }

    public enum Target { Ssh, OpenClaw, KubernetesApi }

    private sealed record World(string BootstrapKey, RoutingCaller Owner, Environment Own, int Foreign);

    private static World _world;

    private readonly ApiHostE2EFixture<MachineRegistrationFieldPinnedE2ETests> _fixture;

    public MachineRegistrationFieldPinnedE2ETests(ApiHostE2EFixture<MachineRegistrationFieldPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync() => _world ??= await SeedWorldAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Agent.Polling)]
    [InlineData(Agent.Listening)]
    [InlineData(Agent.KubernetesAgent)]
    public async Task AgentRegistration_AsTheRegistrarSendsIt_AnswersAsMainDid(Agent agent)
    {
        var suffix = Guid.NewGuid().ToString("N");

        var raw = await RegisterAgentAsync(agent, suffix, _world.Own.Name);

        raw.ShouldBe(await AgentAnswerAsync(agent, suffix));
        (await EnvironmentIdsAsync(AgentMachineName(suffix))).ShouldBe([_world.Own.Id]);
    }

    [Theory]
    [InlineData(Agent.Polling)]
    [InlineData(Agent.Listening)]
    [InlineData(Agent.KubernetesAgent)]
    public async Task AgentReRegistration_OfAMachineWhoseEnvironmentsSpanTwoSpaces_AnswersAsMainDid_AndKeepsThem(Agent agent)
    {
        var suffix = Guid.NewGuid().ToString("N");

        await RegisterAgentAsync(agent, suffix, _world.Own.Name);
        await SetEnvironmentIdsAsync(AgentMachineName(suffix), [_world.Own.Id, _world.Foreign]);

        var raw = await RegisterAgentAsync(agent, suffix, $"{_world.Own.Name},Renamed-{suffix}");

        raw.ShouldBe(await AgentAnswerAsync(agent, suffix));
        (await EnvironmentIdsAsync(AgentMachineName(suffix))).ShouldBe([_world.Own.Id, _world.Foreign]);
    }

    [Theory]
    [InlineData(Target.Ssh)]
    [InlineData(Target.OpenClaw)]
    [InlineData(Target.KubernetesApi)]
    public async Task TargetRegistration_NamingIdsThatMatchNothing_AnswersAsMainDid_AndStoresThem(Target target)
    {
        var name = $"field-{target}-{Guid.NewGuid():N}"[..30].ToLowerInvariant();

        var answer = await _world.Owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/machines/register/{Segment(target)}", TargetBody(target, name, [_world.Own.Id, Missing]));

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Raw.ShouldBe($$"""{"data":{"machineId":{{await MachineIdAsync(name)}},"serverThumbprint":null,"subscriptionUri":null}""" + Envelope);
        (await EnvironmentIdsAsync(name)).ShouldBe([_world.Own.Id, Missing]);
    }

    // ── Agents, as their registrars send it ──────────────────────────────────

    private static string AgentMachineName(string suffix) => $"field-agent-{suffix}";

    private async Task<string> RegisterAgentAsync(Agent agent, string suffix, string environments)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, AgentPath(agent)) { Content = new StringContent(JsonSerializer.Serialize(AgentBody(agent, suffix, environments), RegistrarJson), Encoding.UTF8, "application/json") };
        request.Headers.Add("X-API-KEY", _world.BootstrapKey);

        using var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return await response.Content.ReadAsStringAsync();
    }

    private static string AgentPath(Agent agent) => agent switch
    {
        Agent.Polling => "/api/machines/register/tentacle-polling",
        Agent.Listening => "/api/machines/register/tentacle-listening",
        _ => "/api/machines/register/kubernetes-agent"
    };

    // TentacleRegistrationClient's payload (plus the Kubernetes agent's namespace), or TentacleListeningRegistrar's.
    private static Dictionary<string, object> AgentBody(Agent agent, string suffix, string environments)
    {
        if (agent == Agent.Listening)
            return new() { ["machineName"] = AgentMachineName(suffix), ["uri"] = $"https://field-{suffix}:10933/", ["thumbprint"] = Thumbprint(suffix), ["spaceId"] = SpaceId, ["roles"] = "web", ["environments"] = environments, ["agentVersion"] = "1.9.9" };

        var body = new Dictionary<string, object> { ["machineName"] = AgentMachineName(suffix), ["thumbprint"] = Thumbprint(suffix), ["subscriptionId"] = suffix, ["spaceId"] = SpaceId, ["roles"] = "web", ["environments"] = environments, ["agentVersion"] = "1.9.9", ["releaseName"] = null, ["helmNamespace"] = null, ["chartRef"] = null };

        if (agent == Agent.KubernetesAgent) body["namespace"] = "default";

        return body;
    }

    private static string Thumbprint(string suffix) => suffix[..16].ToUpperInvariant();

    private async Task<string> AgentAnswerAsync(Agent agent, string suffix)
    {
        var machineId = await MachineIdAsync(AgentMachineName(suffix));
        var subscriptionUri = agent == Agent.Listening ? "null" : $"\"poll://{suffix}/\"";

        var serverThumbprint = await _fixture.Run<SelfCertSetting, string>(setting => Task.FromResult(ThumbprintOf(setting)));

        return $$"""{"data":{"machineId":{{machineId}},"serverThumbprint":"{{serverThumbprint}}","subscriptionUri":{{subscriptionUri}}}""" + Envelope;
    }

    private static string ThumbprintOf(SelfCertSetting setting)
    {
        using var certificate = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(setting.Base64), setting.Password);

        return certificate.Thumbprint;
    }

    // ── Targets registered by ids ────────────────────────────────────────────

    private static string Segment(Target target) => target switch
    {
        Target.Ssh => "ssh",
        Target.OpenClaw => "openclaw",
        _ => "kubernetes-api"
    };

    private static object TargetBody(Target target, string name, int[] environmentIds) => target switch
    {
        Target.Ssh => new { spaceId = SpaceId, machineName = name, host = "field.example", environmentIds, resourceReferences = new[] { new { type = 1, resourceId = Missing } } },
        Target.OpenClaw => new { spaceId = SpaceId, machineName = name, baseUrl = "https://claw.example", environmentIds },
        _ => new { spaceId = SpaceId, machineName = name, clusterUrl = "https://kube.example:6443", usePodServiceAccount = true, resourceReferences = Array.Empty<object>(), environmentIds }
    };

    // ── Stored state ─────────────────────────────────────────────────────────

    private Task<int> MachineIdAsync(string name) => _fixture.Run<SquidDbContext, int>(db => db.Set<Machine>().AsNoTracking().Where(m => m.Name == name).Select(m => m.Id).SingleAsync());

    private async Task<int[]> EnvironmentIdsAsync(string name) => JsonSerializer.Deserialize<int[]>(await _fixture.Run<SquidDbContext, string>(db => db.Set<Machine>().AsNoTracking().Where(m => m.Name == name).Select(m => m.EnvironmentIds).SingleAsync()));

    private Task SetEnvironmentIdsAsync(string name, int[] environmentIds)
    {
        var json = JsonSerializer.Serialize(environmentIds);

        return _fixture.Run<SquidDbContext>(db => db.Set<Machine>().Where(m => m.Name == name).ExecuteUpdateAsync(s => s.SetProperty(m => m.EnvironmentIds, json)));
    }

    // ── World ────────────────────────────────────────────────────────────────

    private async Task<World> SeedWorldAsync()
    {
        var otherSpace = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var bootstrapKey = $"field-bootstrap-{Guid.NewGuid():N}";

        await _fixture.AddApiKeyAsync(CurrentUsers.InternalUser.Id, bootstrapKey);

        var owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], SpaceId);

        return new World(bootstrapKey, owner, await AddEnvironmentAsync(SpaceId), (await AddEnvironmentAsync(otherSpace)).Id);
    }

    private async Task<Environment> AddEnvironmentAsync(int spaceId)
    {
        var slug = $"field-{Guid.NewGuid():N}";
        var environment = new Environment { Name = slug, Slug = slug, SpaceId = spaceId, SortOrder = 0 };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(environment);
            await unitOfWork.SaveChangesAsync();
        });

        return environment;
    }
}
