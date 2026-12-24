using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence.Db;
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
public class AppOwnershipE2ETests(ApiHostE2EFixture<AppOwnershipE2ETests> fixture) : IClassFixture<ApiHostE2EFixture<AppOwnershipE2ETests>>, IAsyncLifetime
{
    private const string PackageId = "Shop";

    private readonly DeliveryApi _api = new(fixture.Client);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"squid-e2e-owner-{Guid.NewGuid():N}");

    public Task InitializeAsync() => PackageFiles.UseSeededStoreAtAsync(fixture, _root);

    public Task DisposeAsync()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);

        return Task.CompletedTask;
    }

    [Fact]
    public async Task WhoPublishesAnApp_ManagesItFromThenOn()
    {
        await PackageFiles.SeedPublishTargetAsync(fixture, "web");
        await PushAsync();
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

    private Task PushAsync()
    {
        var bytes = PackageFiles.Zip("shop");

        return fixture.Run<IBuiltInPackagePushService>(push => push.PushAsync(new PushBuiltInPackageCommand { SpaceId = 1, FileName = $"{PackageId}.1.0.0.zip", Version = "1.0.0", Content = new MemoryStream(bytes), DeclaredSizeBytes = bytes.Length }, CancellationToken.None));
    }

    private async Task<int> MachineIdAsync()
    {
        var id = 0;
        await fixture.Run<IRepository>(async repository => id = await repository.QueryNoTracking<Machine>(m => m.Name == "web").Select(m => m.Id).SingleAsync());

        return id;
    }
}
