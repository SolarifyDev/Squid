using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence;
using Squid.Message.Constants;
using Squid.E2ETests.Infrastructure;
using Xunit;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Authentication;

/// <summary>
/// High fidelity: the production API host on a TestServer over a real, isolated Postgres database and real Redis. An agent registers the
/// way <c>TentacleRegistrationClient</c> does: a POST to the registration route with the install-script bootstrap API key (owned by the
/// internal service account, which holds its system-level role) and the client's JSON body, with no <c>X-Space-Id</c> header. Whether the
/// body names the agent's space (the client's default is 1) or names none, the machine is bound to the named environment, and registering
/// again updates the same machine.
/// </summary>
[Trait("Category", "E2E")]
public class AgentRegistrationApiE2ETests : IClassFixture<ApiHostE2EFixture<AgentRegistrationApiE2ETests>>
{
    private readonly ApiHostE2EFixture<AgentRegistrationApiE2ETests> _fixture;

    public AgentRegistrationApiE2ETests(ApiHostE2EFixture<AgentRegistrationApiE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData("api/machines/register/tentacle-polling", 1)]
    [InlineData("api/machines/register/tentacle-polling", null)]
    [InlineData("api/machines/register/kubernetes-agent", 1)]
    [InlineData("api/machines/register/kubernetes-agent", null)]
    public async Task AgentRegisteringWithTheBootstrapKey_IsBoundToItsEnvironment_AndReRegistersInPlace(string route, int? spaceId)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var bootstrapKey = $"bootstrap-{suffix}";
        var environmentId = await SeedEnvironmentAsync($"Registration-{suffix}");

        await _fixture.AddApiKeyAsync(CurrentUsers.InternalUser.Id, bootstrapKey);

        var first = await RegisterAsync(route, bootstrapKey, Body(suffix, spaceId));
        var second = await RegisterAsync(route, bootstrapKey, Body(suffix, spaceId));

        second.ShouldBe(first, customMessage: "registering again must update the same machine");
        (await EnvironmentIdsOfAsync(first)).ShouldBe([environmentId], customMessage: "the machine must be bound to the environment the agent named");
    }

    private static Dictionary<string, object> Body(string suffix, int? spaceId)
    {
        var body = new Dictionary<string, object>
        {
            ["machineName"] = $"agent-{suffix}",
            ["thumbprint"] = suffix[..16].ToUpperInvariant(),
            ["subscriptionId"] = $"subscription-{suffix}",
            ["roles"] = "web",
            ["environments"] = $"Registration-{suffix}",
            ["agentVersion"] = "1.0.0"
        };

        if (spaceId.HasValue) body["spaceId"] = spaceId.Value;

        return body;
    }

    private async Task<int> RegisterAsync(string route, string bootstrapKey, Dictionary<string, object> body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/" + route) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        request.Headers.Add("X-API-KEY", bootstrapKey);

        var response = await _fixture.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var root = JsonDocument.Parse(text).RootElement;

        response.StatusCode.ShouldBe(HttpStatusCode.OK, customMessage: text);
        root.GetProperty("code").GetInt32().ShouldBe(200, customMessage: text);

        return root.GetProperty("data").GetProperty("machineId").GetInt32();
    }

    private async Task<int> SeedEnvironmentAsync(string name)
    {
        var id = 0;

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var environment = new DeploymentEnvironment { Name = name, Slug = name.ToLowerInvariant(), SpaceId = 1 };

            await repository.InsertAsync(environment);
            await unitOfWork.SaveChangesAsync();

            id = environment.Id;
        });

        return id;
    }

    private async Task<int[]> EnvironmentIdsOfAsync(int machineId)
    {
        var json = string.Empty;

        await _fixture.Run<SquidDbContext>(async db => json = (await db.Set<Machine>().AsNoTracking().SingleAsync(m => m.Id == machineId)).EnvironmentIds);

        return JsonSerializer.Deserialize<int[]>(json);
    }
}
