using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Client;
using Shouldly;
using Squid.Api.Mcp;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing.Feeds;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Enums.Account;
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

    // The whole way of somebody who owns one app and nothing else: the packages of the space stay closed to them.
    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task ProjectOwner_UploadsAVersionOfTheirApp_TakesItBack_AndPublishesTheNext(Credential credential)
    {
        var packageId = $"Own-{credential}";
        await PushAsync(packageId, "1.0.0");
        await PushAsync($"Elsewhere-{credential}", "1.0.0");
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var app = await PublishNewAsync(packageId);
        var other = await PublishNewAsync($"Elsewhere-{credential}");
        var person = await CreateOwnerAsync();
        var versions = $"/api/v2/apps/{app}/versions";

        var before = await SendAsync(HttpMethod.Get, $"/api/v2/apps/{app}");
        before.Data!["canUpload"]!.GetValue<bool>().ShouldBeTrue(before.Raw);
        before.Data.AsObject().ContainsKey("uploadRefusal").ShouldBeFalse();
        (await _api.GetAsync(publisher, "/api/v2/apps")).Raw.ShouldNotContain("canUpload", Case.Insensitive, "the list does not say it");

        var pushed = await SendAsync(HttpMethod.Post, $"{versions}?fileName=whatever.zip&version=1.1.0&projectId={other}&replace=true&source=cli&packageId=Elsewhere-{credential}", PackageFiles.Zip("one"));
        pushed.Status.ShouldBe(HttpStatusCode.OK, pushed.Raw);
        pushed.Data!["package"]!["packageId"]!.GetValue<string>().ShouldBe(packageId, "the path says which app, and the app which package");
        pushed.Data["package"]!["source"]!.GetValue<string>().ShouldBe("app");

        (await SendAsync(HttpMethod.Post, $"{versions}?fileName=whatever.zip&version=1.1.0&replace=true", PackageFiles.Zip("two"))).Status.ShouldBe(HttpStatusCode.Conflict);

        (await SendAsync(HttpMethod.Delete, $"/api/v2/packages/{packageId}/versions/1.1.0")).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Post, $"/api/v2/packages/{packageId}/versions?fileName=whatever.zip&version=1.2.0", PackageFiles.Zip("two"))).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Post, $"/api/v2/apps/{other}/versions?fileName=whatever.zip&version=1.2.0", PackageFiles.Zip("two"))).Status.ShouldBeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
        (await SendAsync(HttpMethod.Delete, $"{versions}/1.0.0")).Status.ShouldBe(HttpStatusCode.Conflict);

        var takenBack = await SendAsync(HttpMethod.Delete, $"{versions}/1.1.0");
        takenBack.Status.ShouldBe(HttpStatusCode.OK, takenBack.Raw);
        takenBack.Data!["deleted"]!.GetValue<bool>().ShouldBeTrue();
        (await SendAsync(HttpMethod.Delete, $"{versions}/1.1.0")).Status.ShouldBe(HttpStatusCode.NotFound);

        var file = PackageFiles.Zip("two");
        var ticket = await SendAsync(HttpMethod.Post, $"/api/v2/apps/{app}/upload-tickets", new { version = "1.2.0", sizeBytes = file.Length, sha256 = Convert.ToHexString(SHA256.HashData(file)) });
        ticket.Status.ShouldBe(HttpStatusCode.OK, ticket.Raw);
        using var uploaded = await fixture.Client.PostAsync(ticket.Data!["uploadUrl"]!.GetValue<string>(), new ByteArrayContent(file));
        uploaded.StatusCode.ShouldBe(HttpStatusCode.OK, await uploaded.Content.ReadAsStringAsync());
        var published = await SendAsync(HttpMethod.Post, "/api/v2/apps/publish", new { projectId = app, packageId, version = "1.2.0" });
        published.Status.ShouldBe(HttpStatusCode.OK, published.Raw);
        (await SendAsync(HttpMethod.Delete, $"{versions}/1.2.0")).Status.ShouldBe(HttpStatusCode.Conflict, "its release uses it");

        Task<DeliveryResponse> SendAsync(HttpMethod method, string path, object body = null) => _api.SendAsync(person, credential, 1, method, path, body);

        async Task<int> PublishNewAsync(string id)
        {
            var made = await _api.PostAsync(publisher, "/api/v2/apps/publish", new { name = id, machineId = await MachineIdAsync(), packageId = id, version = "1.0.0" });
            made.Status.ShouldBe(HttpStatusCode.OK, made.Raw);

            return made.Data!["projectId"]!.GetValue<int>();
        }

        async Task<DeliveryCaller> CreateOwnerAsync()
        {
            var (made, id) = await CreatePersonAsync();
            await GiveOwnerAsync(publisher, app, id);

            return made;
        }
    }

    // Somebody whose rights are of the whole space, so that losing the app does not take them away too.
    [Fact]
    public async Task ATicketOfAnAppDeletedSince_IsAnsweredNotFound_AndStoresNothing()
    {
        const string packageId = "Deleted-Since";
        await PushAsync(packageId, "1.0.0");
        var owner = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 1);
        var made = await _api.PostAsync(owner, "/api/v2/apps/publish", new { name = packageId, machineId = await MachineIdAsync(), packageId, version = "1.0.0" });
        made.Status.ShouldBe(HttpStatusCode.OK, made.Raw);
        var app = made.Data!["projectId"]!.GetValue<int>();
        var file = PackageFiles.Zip("next");
        var ticket = await _api.PostAsync(owner, $"/api/v2/apps/{app}/upload-tickets", new { version = "1.1.0", sizeBytes = file.Length, sha256 = Convert.ToHexString(SHA256.HashData(file)) });
        ticket.Status.ShouldBe(HttpStatusCode.OK, ticket.Raw);

        var deleted = await _api.SendAsync(owner, Credential.Jwt, 1, HttpMethod.Delete, $"/api/v2/projects/{app}");
        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);

        using var refused = await fixture.Client.PostAsync(ticket.Data!["uploadUrl"]!.GetValue<string>(), new ByteArrayContent(file));
        var answer = JsonNode.Parse(await refused.Content.ReadAsStringAsync())!;

        refused.StatusCode.ShouldBe(HttpStatusCode.NotFound, answer.ToJsonString());
        answer["code"]!.GetValue<int>().ShouldBe(404);
        answer["msg"]!.GetValue<string>().ShouldBe($"App {app} not found");
        (await VersionsOfAsync(packageId)).ShouldBe(["1.0.0"]);
    }

    // The same way with no UI: the AI agent of somebody who owns one app is refused the package upload, is told of the app's own, and brings the next version online with it.
    [Fact]
    public async Task TheAgentOfAProjectOwner_UploadsAndPublishesTheNextVersion_OverMcp()
    {
        await PushAsync("Agent", "1.0.0");
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var app = (await _api.PostAsync(publisher, "/api/v2/apps/publish", new { name = "Agent", machineId = await MachineIdAsync(), packageId = "Agent", version = "1.0.0" })).Data!["projectId"]!.GetValue<int>();
        var other = (await DeliverySeed.CreateAsync(fixture, "not-the-agents")).ProjectId;
        var (person, personId) = await CreatePersonAsync();
        await GiveOwnerAsync(publisher, app, personId);

        await using var agent = await ConnectAgentAsync(person);
        var file = PackageFiles.Zip("two");
        var about = new { version = "1.1.0", sizeBytes = file.Length, sha256 = Convert.ToHexString(SHA256.HashData(file)) };

        var refused = await CallAsync(McpTools.PreparePackageUpload, new { packageId = "Agent", about.version, about.sizeBytes, about.sha256 });
        refused["missingPermission"]!.GetValue<string>().ShouldBe("FeedEdit", refused.ToJsonString());
        refused["nextStep"]!.GetValue<string>().ShouldContain(McpTools.PrepareAppUpload);
        (await CallAsync(McpTools.PrepareAppUpload, new { projectId = other, about.version, about.sizeBytes, about.sha256 }))["code"]!.GetValue<int>().ShouldBeOneOf(403, 404);

        var ticket = await CallAsync(McpTools.PrepareAppUpload, new { projectId = app, about.version, about.sizeBytes, about.sha256 });
        using var uploaded = await fixture.Client.PostAsync(ticket["data"]!["uploadUrl"]!.GetValue<string>(), new ByteArrayContent(file));
        uploaded.StatusCode.ShouldBe(HttpStatusCode.OK, await uploaded.Content.ReadAsStringAsync());

        var stored = (await CallAsync(McpTools.WaitUpload, new { ticketId = ticket["data"]!["ticketId"]!.GetValue<string>(), waitSeconds = 1 }))["data"]!;
        (stored["state"]!.GetValue<string>(), stored["packageId"]!.GetValue<string>(), stored["version"]!.GetValue<string>()).ShouldBe(("Uploaded", "Agent", "1.1.0"), stored.ToJsonString());

        var plan = await CallAsync(McpTools.PreviewPlan, new { operations = new[] { new { @ref = "publish", operationId = "App_PublishApp", body = new { projectId = app, packageId = "Agent", version = "1.1.0" } } } });
        var unconfirmed = await CallAsync(McpTools.ApplyPlan, plan["applyWith"] ?? throw new InvalidOperationException(plan.ToJsonString()));
        var confirmed = plan["applyWith"]!.DeepClone();
        confirmed["confirmedPlanId"] = unconfirmed["data"]!["planId"]!.GetValue<string>();
        var applied = await CallAsync(McpTools.ApplyPlan, confirmed);

        applied["data"]!["operations"]![0]!["data"]!["projectId"]!.GetValue<int>().ShouldBe(app, applied.ToJsonString());

        async Task<JsonNode> CallAsync(string tool, object arguments)
        {
            var taken = JsonSerializer.SerializeToNode(arguments)!.AsObject().ToDictionary(a => a.Key, a => (object)a.Value);
            var result = await agent.CallToolAsync(tool, taken);

            return JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;
        }
    }

    private async Task GiveOwnerAsync(DeliveryCaller publisher, int app, int personId)
    {
        var userRoleId = 0;
        await fixture.Run<IRepository>(async repository => userRoleId = await repository.QueryNoTracking<UserRole>(r => r.Name == BuiltInRoles.ProjectOwner.Name).Select(r => r.Id).SingleAsync());
        (await _api.PostAsync(publisher, $"/api/v2/projects/{app}/access/roles", new { userIds = new[] { personId }, userRoleId, allEnvironments = true })).Status.ShouldBe(HttpStatusCode.OK);
    }

    private async Task<McpClient> ConnectAgentAsync(DeliveryCaller person)
    {
        var made = await _api.SendAsync(person, Credential.Jwt, 1, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = "agent", kind = (int)ApiKeyKind.AiAgent });
        made.Status.ShouldBe(HttpStatusCode.OK, made.Raw);

        var options = new HttpClientTransportOptions { Endpoint = new Uri(fixture.Client.BaseAddress!, McpEndpoint.Path), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = new Dictionary<string, string> { ["X-API-KEY"] = made.Data!["apiKey"]!.GetValue<string>(), ["X-Space-Id"] = "1" } };

        return await McpClient.CreateAsync(new HttpClientTransport(options, fixture.Client));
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

    private async Task<List<string>> VersionsOfAsync(string packageId)
    {
        var versions = new List<string>();
        await fixture.Run<IRepository>(async repository => versions = await repository.QueryNoTracking<BuiltInPackage>(p => p.PackageId == packageId).Select(p => p.Version).ToListAsync());

        return versions;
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
