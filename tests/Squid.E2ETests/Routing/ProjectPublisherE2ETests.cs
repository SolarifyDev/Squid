using System.Linq;
using System.Net;
using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: a project owner gives a person the role Project Publisher for one environment, over HTTP through the production API host on a TestServer over a real, isolated Postgres database.
/// They deploy an existing release there and nowhere else, change nothing and read no account or certificate.
/// </summary>
[Trait("Category", "E2E")]
public class ProjectPublisherE2ETests(ApiHostE2EFixture<ProjectPublisherE2ETests> fixture) : IClassFixture<ApiHostE2EFixture<ProjectPublisherE2ETests>>
{
    private readonly DeliveryApi _api = new(fixture.Client);

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task WhoeverHoldsIt_DeploysWhatExists_WhereTheyMay_AndReadsNoAccount(Credential credential)
    {
        var world = await DeliverySeed.CreateAsync(fixture, $"publisher-{Guid.NewGuid():N}"[..24]);
        var elsewhere = await DeliverySeed.CreateAsync(fixture, $"elsewhere-{Guid.NewGuid():N}"[..24]);
        var owner = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.ProjectOwner, 1, world.ProjectId);
        var spaceOwner = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 1);
        var release = await _api.PostAsync(owner, "/api/v2/releases", new { version = "1.0.0", projectId = world.ProjectId, channelId = world.ChannelId });
        var releaseId = release.Data!["id"]!.GetValue<int>();
        var (person, personId) = await CreatePersonAsync();

        (await GiveAsync(owner, world, personId, BuiltInRoles.ProjectDeployer)).Status.ShouldBe(HttpStatusCode.Forbidden);
        var given = await GiveAsync(owner, world, personId, BuiltInRoles.ProjectPublisher);
        given.Status.ShouldBe(HttpStatusCode.OK, given.Raw);

        var deployed = await SendAsync(HttpMethod.Post, "/api/v2/deployments", new { releaseId, environmentId = world.EnvironmentId });
        deployed.Status.ShouldBe(HttpStatusCode.Created, deployed.Raw);
        (await SendAsync(HttpMethod.Get, deployed.Header("Location"))).Status.ShouldBe(HttpStatusCode.OK);

        (await SendAsync(HttpMethod.Post, "/api/v2/deployments", new { releaseId, environmentId = elsewhere.EnvironmentId })).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Post, "/api/v2/releases", new { version = "2.0.0", projectId = world.ProjectId, channelId = world.ChannelId })).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Get, $"/api/v2/projects/{world.ProjectId}/access/roles")).Status.ShouldBe(HttpStatusCode.Forbidden);

        foreach (var path in new[] { "/api/v2/deployment-accounts", "/api/v2/certificates" })
        {
            (await SendAsync(HttpMethod.Get, path)).Status.ShouldBe(HttpStatusCode.Forbidden, path);
            (await _api.GetAsync(spaceOwner, path)).Status.ShouldBe(HttpStatusCode.OK, path);
        }

        Task<DeliveryResponse> SendAsync(HttpMethod method, string path, object body = null) => _api.SendAsync(person, credential, 1, method, path, body);
    }

    private async Task<DeliveryResponse> GiveAsync(DeliveryCaller caller, DeliveryWorld world, int userId, BuiltInRoleDefinition role)
    {
        var userRoleId = 0;
        await fixture.Run<IRepository>(async repository => userRoleId = await repository.QueryNoTracking<UserRole>(r => r.Name == role.Name).Select(r => r.Id).SingleAsync());

        return await _api.PostAsync(caller, $"/api/v2/projects/{world.ProjectId}/access/roles", new { userIds = new[] { userId }, userRoleId, environmentIds = new[] { world.EnvironmentId } });
    }

    // Somebody with both credentials and no role at all.
    private async Task<(DeliveryCaller Person, int Id)> CreatePersonAsync()
    {
        var name = $"person-{Guid.NewGuid():N}"[..20];
        var apiKey = $"person-key-{Guid.NewGuid():N}";
        var jwt = (await IdentityTestUsers.CreatePersonAsync(fixture, name)).Jwt;
        var id = await IdentityTestUsers.UserIdAsync(fixture, name);

        await fixture.AddApiKeyAsync(id, apiKey);

        return (new DeliveryCaller(jwt, apiKey), id);
    }
}
