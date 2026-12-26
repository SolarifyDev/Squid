using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing.Feeds;
using Squid.Message.Commands.BuiltInPackages;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: <c>POST api/v2/apps/publish</c> over HTTP through the production API host on a TestServer over a real, isolated Postgres database, by somebody who may only publish. The app is
/// theirs afterwards, on the same sign-in and with their API key. Nothing is run on the server: no target answers.
/// </summary>
[Trait("Category", "E2E")]
public class AppOwnershipE2ETests(AppOwnershipE2ETests.Host fixture) : IClassFixture<AppOwnershipE2ETests.Host>
{
    private const string PackageId = "Shop";

    private readonly DeliveryApi _api = new(fixture.Client);

    /// <summary>One package store and one server for all tests of the class.</summary>
    public sealed class Host : ApiHostE2EFixture<AppOwnershipE2ETests>, IAsyncLifetime
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"squid-e2e-owner-{Guid.NewGuid():N}");

        public int EnvironmentId { get; private set; }

        async Task IAsyncLifetime.InitializeAsync()
        {
            await InitializeAsync();
            await PackageFiles.UseSeededStoreAtAsync(this, _root);
            EnvironmentId = await PackageFiles.SeedPublishTargetAsync(this, "web");
        }

        async Task IAsyncLifetime.DisposeAsync()
        {
            await DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task WhoPublishesAnApp_ManagesItFromThenOn()
    {
        await PushAsync(PackageId, "1.0.0");
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var other = (await DeliverySeed.CreateAsync(fixture, "others")).ProjectId;

        var published = await _api.PostAsync(publisher, "/api/v2/apps/publish", new { name = "Shop", machineId = await MachineIdAsync(), packageId = PackageId, version = "1.0.0" });

        published.Status.ShouldBe(HttpStatusCode.OK, published.Raw);
        var app = $"/api/v2/projects/{published.Data!["projectId"]}";

        var roles = await _api.GetAsync(publisher, $"{app}/access/roles");
        roles.Status.ShouldBe(HttpStatusCode.OK, roles.Raw);
        var owner = roles.Data!["items"]!.AsArray().Single()!;
        (owner["userRoleName"]!.GetValue<string>(), owner["allEnvironments"]!.GetValue<bool>()).ShouldBe(("Project Owner", true));

        foreach (var credential in new[] { Credential.Jwt, Credential.ApiKey })
            (await _api.SendAsync(publisher, credential, 1, HttpMethod.Put, $"{app}/access", new { access = 1 })).Status.ShouldBe(HttpStatusCode.OK);

        (await _api.GetAsync(publisher, app)).Status.ShouldBe(HttpStatusCode.OK, "their own role lets them into the project they made private");
        (await _api.SendAsync(publisher, Credential.Jwt, 1, HttpMethod.Put, $"/api/v2/projects/{other}/access", new { access = 1 })).Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    // Their role is on that one project only, also when it is limited to where the app runs; the package and the server belong to no project.
    [Theory]
    [InlineData(Credential.Jwt, false)]
    [InlineData(Credential.ApiKey, true)]
    public async Task ProjectOwner_PublishesANewVersionOfTheirApp_AndNothingElse(Credential credential, bool onlyWhereItRuns)
    {
        var packageId = $"Shop-{credential}";
        await PushAsync(packageId, "1.0.0");
        await PushAsync(packageId, "1.1.0");
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var machineId = await MachineIdAsync();
        var elsewhere = await DeliverySeed.CreateAsync(fixture, $"elsewhere-{credential}");
        var otherSpace = await DeliverySeed.CreateAsync(fixture, $"other-space-{credential}", 2);
        var app = (await _api.PostAsync(publisher, "/api/v2/apps/publish", new { name = packageId, machineId, packageId, version = "1.0.0" })).Data!["projectId"]!.GetValue<int>();
        var (person, personId) = await CreatePersonAsync();

        // An owner limited to another environment may not touch where the app runs.
        await GiveOwnerAsync([elsewhere.EnvironmentId]);
        (await PublishAsync(new { projectId = app, packageId, version = "1.1.0" })).Status.ShouldBe(HttpStatusCode.Forbidden);

        await GiveOwnerAsync(onlyWhereItRuns ? [fixture.EnvironmentId] : []);

        foreach (var command in new object[] { new { projectId = app, packageId, version = "1.1.0" }, new { projectId = app, machineId, packageId, version = "1.1.0" } })
        {
            var published = await PublishAsync(command);
            published.Status.ShouldBe(HttpStatusCode.OK, published.Raw);
            published.Data!["projectId"]!.GetValue<int>().ShouldBe(app);
        }

        foreach (var command in new object[] { new { machineId, packageId, version = "1.1.0" }, new { projectId = 0, machineId, packageId, version = "1.1.0" } })
        {
            var refused = await PublishAsync(command);
            refused.Status.ShouldBe(HttpStatusCode.Forbidden, refused.Raw);
            refused.Raw.ShouldContain("ProjectCreate");
        }

        // Neither for a project of this space nor for one of another, and none is made.
        var projects = await CountProjectsAsync();
        (await PublishAsync(new { projectId = elsewhere.ProjectId, machineId, packageId, version = "1.1.0" })).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await PublishAsync(new { projectId = otherSpace.ProjectId, machineId, packageId, version = "1.1.0" })).Status.ShouldBeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
        (await CountProjectsAsync()).ShouldBe(projects);

        Task<DeliveryResponse> PublishAsync(object command) => _api.SendAsync(person, credential, 1, HttpMethod.Post, "/api/v2/apps/publish", command);

        async Task GiveOwnerAsync(int[] environmentIds)
        {
            var roles = $"/api/v2/projects/{app}/access/roles";
            var held = (await _api.GetAsync(publisher, roles)).Data!["items"]!.AsArray().SingleOrDefault(r => r!["userId"]?.GetValue<int>() == personId);
            if (held != null) (await _api.SendAsync(publisher, Credential.Jwt, 1, HttpMethod.Delete, $"{roles}/{held["id"]}")).Status.ShouldBe(HttpStatusCode.OK);

            var userRoleId = 0;
            await fixture.Run<IRepository>(async repository => userRoleId = await repository.QueryNoTracking<UserRole>(r => r.Name == BuiltInRoles.ProjectOwner.Name).Select(r => r.Id).SingleAsync());
            var given = await _api.PostAsync(publisher, roles, new { userIds = new[] { personId }, userRoleId, environmentIds, allEnvironments = environmentIds.Length == 0 });
            given.Status.ShouldBe(HttpStatusCode.OK, given.Raw);
        }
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

    private Task PushAsync(string packageId, string version)
    {
        var bytes = PackageFiles.Zip("shop");

        return fixture.Run<IBuiltInPackagePushService>(push => push.PushAsync(new PushBuiltInPackageCommand { SpaceId = 1, FileName = $"{packageId}.{version}.zip", Version = version, Content = new MemoryStream(bytes), DeclaredSizeBytes = bytes.Length }, CancellationToken.None));
    }

    private async Task<int> CountProjectsAsync()
    {
        var count = 0;
        await fixture.Run<IRepository>(async repository => count = await repository.QueryNoTracking<Project>().CountAsync());

        return count;
    }

    private async Task<int> MachineIdAsync()
    {
        var id = 0;
        await fixture.Run<IRepository>(async repository => id = await repository.QueryNoTracking<Machine>(m => m.Name == "web").Select(m => m.Id).SingleAsync());

        return id;
    }
}
