using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Squid.Api.Mcp;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Plans;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.Mcp;

/// <summary>
/// High fidelity: an AI agent plans a release with nothing but a project id over the built-in MCP endpoint, driven by the official ModelContextProtocol C#
/// client against the production API host on real Kestrel (free loopback port) over a real, isolated Postgres database, with the real built-in feed index as
/// the package source. The preview (a Medium plan, the release previewer through the whole plan service) names the default channel, the next version and each
/// package step's version with why; applying it stores exactly those. A selection the agent makes wins over the feed; a step whose feed holds nothing is a
/// blocker under its stable code with nothing to apply; a version pushed after the preview makes the apply drift instead of storing a version nobody saw.
/// The project read carries defaultChannelId and the release list finds a release by version.
/// </summary>
[Trait("Category", "McpE2E")]
public class McpReleasePlanE2ETests : IClassFixture<KestrelApiHostE2EFixture<McpReleasePlanE2ETests>>, IAsyncLifetime
{
    private const string CurrentProtocol = "2026-07-28";
    private const string Policy = "/api/v2/spaces/agent-policy";

    private readonly KestrelApiHostE2EFixture<McpReleasePlanE2ETests> _fixture;
    private readonly DeliveryApi _api;

    private string _agentKey;
    private DeliveryCaller _administrator;
    private int _feedId;

    public McpReleasePlanE2ETests(KestrelApiHostE2EFixture<McpReleasePlanE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        var owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);

        _agentKey = await CreateAgentKeyAsync(owner.Jwt);
        _administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        _feedId = await _fixture.Run<IRepository, int>(async repository => (await repository.Query<ExternalFeed>(f => f.SpaceId == 1 && f.FeedType == BuiltInFeed.FeedType).FirstAsync()).Id);

        await SetPolicyAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task OnlyAProjectId_PreviewsTheResolvedVersions_AndApplyingStoresThem()
    {
        var app = await CreateAppAsync();
        await AddPackagesAsync(app.Package, "1.0.0", "1.3.0", "1.2.0");
        await CreateReleaseOverRestAsync(app.World, "2.4.0");
        await using var client = await ConnectAsync();

        var plan = await PreviewAsync(client, new { projectId = app.World.ProjectId });
        var operation = Data(plan.Result)["operations"]![0]!;
        var rich = operation["rich"]!;

        rich["channelId"]!.GetValue<int>().ShouldBe(app.World.ChannelId);
        rich["channelIsProjectDefault"]!.GetValue<bool>().ShouldBeTrue();
        (rich["version"]!.GetValue<string>(), rich["versionSource"]!.GetValue<string>()).ShouldBe(("2.4.1", "NextAfterLatest"));
        var package = rich["packages"]!.AsArray().ShouldHaveSingleItem()!;
        (package["version"]!.GetValue<string>(), package["source"]!.GetValue<string>(), package["packageId"]!.GetValue<string>()).ShouldBe(("1.3.0", "LatestInFeed", app.Package));
        operation["details"]!.AsArray().Select(d => d!.GetValue<string>()).ShouldContain($"Step \"Deploy app\": package {app.Package} 1.3.0 from feed \"{FeedName()}\" (the latest version in the feed)", Text(plan.Result));

        var applied = Data(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan)));
        var releaseId = applied["operations"]![0]!["data"]!["id"]!.GetValue<int>();

        applied["status"]!.GetValue<string>().ShouldBe("Applied", applied.ToJsonString());
        (await StoredAsync(releaseId)).ShouldBe(("2.4.1", app.World.ChannelId, $"Deploy app:{app.Package}:1.3.0"));
    }

    [Fact]
    public async Task ASelectedVersion_WinsOverTheFeed()
    {
        var app = await CreateAppAsync();
        await AddPackagesAsync(app.Package, "1.0.0", "1.3.0");
        await using var client = await ConnectAsync();

        var plan = await PreviewAsync(client, new { projectId = app.World.ProjectId, version = "5.0.0", selectedPackages = new[] { new { actionName = "Deploy app", packageReferenceName = app.Package, feedId = _feedId, version = "1.0.0" } } });
        var applied = Data(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan)));

        Data(plan.Result)["operations"]![0]!["rich"]!["packages"]![0]!["source"]!.GetValue<string>().ShouldBe("Selected");
        (await StoredAsync(applied["operations"]![0]!["data"]!["id"]!.GetValue<int>())).ShouldBe(("5.0.0", app.World.ChannelId, $"Deploy app:{app.Package}:1.0.0"));
    }

    [Fact]
    public async Task NoVersionInTheFeed_IsABlocker_WithNothingToApply()
    {
        var app = await CreateAppAsync();
        await using var client = await ConnectAsync();

        var result = await CallAsync(client, McpTools.PlanCreateRelease, new { projectId = app.World.ProjectId, version = "1.0.0" });
        var blocker = Data(result)["operations"]![0]!["blockers"]!.AsArray().ShouldHaveSingleItem()!;

        blocker["code"]!.GetValue<string>().ShouldBe(PlanIssueCodes.PackageVersionNotFound, Text(result));
        blocker["message"]!.GetValue<string>().ShouldContain("'Deploy app'");
        Structured(result)["applyWith"].ShouldBeNull();
        Structured(result)["nextStep"]!.GetValue<string>().ShouldContain($"{PlanIssueCodes.PackageVersionNotFound}: {McpNextSteps.ForKind(PlanIssueCodes.PackageVersionNotFound)}");
        (await CountReleasesAsync(app.World.ProjectId)).ShouldBe(0);
    }

    [Fact]
    public async Task AVersionPushedAfterThePreview_MakesTheApplyDrift_AndStoresNothing()
    {
        var app = await CreateAppAsync();
        await AddPackagesAsync(app.Package, "1.0.0");
        await using var client = await ConnectAsync();

        var plan = await PreviewAsync(client, new { projectId = app.World.ProjectId, version = "1.0.0" });
        await AddPackagesAsync(app.Package, "1.1.0");
        var refused = await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan), expectError: true);

        Structured(refused)["errorKind"]!.GetValue<string>().ShouldBe("PlanDrifted", Text(refused));
        (await CountReleasesAsync(app.World.ProjectId)).ShouldBe(0);
    }

    // A channel an earlier operation of the plan creates: the preview does not default it (nor work packages out from the default channel); the apply
    // works them out for the channel the earlier operation created.
    [Fact]
    public async Task AChannelFromAnEarlierOperation_IsNotDefaulted_AndTheApplyWorksItOut()
    {
        var app = await CreateAppAsync();
        await AddPackagesAsync(app.Package, "1.0.0", "1.4.0");
        await using var client = await ConnectAsync();
        var channelName = $"hotfix-{Guid.NewGuid():N}"[..20];
        var operations = new object[]
        {
            new { @ref = "channel", operationId = "Channel_CreateChannel", body = new { channel = new { name = channelName, slug = channelName, projectId = app.World.ProjectId, spaceId = 1 } } },
            new { @ref = "release", operationId = "Release_CreateRelease", body = new { projectId = app.World.ProjectId, channelId = new Dictionary<string, string> { ["$ref"] = "channel", ["path"] = "/id" }, version = "9.0.0" } }
        };

        var result = await CallAsync(client, McpTools.PreviewPlan, new { operations, spaceId = 1 });
        var release = Data(result)["operations"]![1]!;

        release["blockers"]!.AsArray().ShouldBeEmpty(Text(result));
        release["rich"]!["channelFromEarlierOperation"]!.GetValue<bool>().ShouldBeTrue();
        release["rich"]!["packagesFromEarlierOperation"]!.GetValue<bool>().ShouldBeTrue();
        release["details"]!.AsArray().Select(d => d!.GetValue<string>()).ShouldContain("Channel: from an earlier operation, known when the plan is applied");

        var applied = Data(await CallAsync(client, McpTools.ApplyPlan, (JsonObject)Structured(result)["applyWith"]!.DeepClone()));
        var channelId = applied["operations"]![0]!["data"]!["id"]!.GetValue<int>();
        var releaseId = applied["operations"]![1]!["data"]!["id"]!.GetValue<int>();

        applied["status"]!.GetValue<string>().ShouldBe("Applied", applied.ToJsonString());
        (await StoredAsync(releaseId)).ShouldBe(("9.0.0", channelId, $"Deploy app:{app.Package}:1.4.0"));
    }

    // A person (not an AI agent) creating a release whose package step has no version gets it stored as before, with no selection for the step; the
    // canonical route answers a warning naming the step, the legacy route answers exactly what it always did.
    [Fact]
    public async Task APersonsReleaseWithAStepWithoutAVersion_IsStored_WithAWarningOnTheCanonicalRouteOnly()
    {
        var app = await CreateAppAsync();

        var canonical = await _api.PostAsync(_administrator, "/api/v2/releases", new { projectId = app.World.ProjectId, version = "1.0.0" });
        var legacy = await _api.PostAsync(_administrator, "/api/releases/create", new { projectId = app.World.ProjectId, channelId = app.World.ChannelId, version = "1.0.1" });

        canonical.Status.ShouldBe(HttpStatusCode.Created, canonical.Raw);
        var warning = canonical.Body!["warnings"]!.AsArray().ShouldHaveSingleItem()!;
        (warning["field"]!.GetValue<string>(), warning["key"]!.GetValue<string>()).ShouldBe(("SelectedPackages", "Deploy app"));
        legacy.Body!.AsObject().ContainsKey("warnings").ShouldBeFalse(legacy.Raw);
        (await StoredAsync(canonical.Data!["id"]!.GetValue<int>())).ShouldBe(("1.0.0", app.World.ChannelId, string.Empty));
    }

    [Fact]
    public async Task TheProjectRead_HasItsDefaultChannel_AndTheReleaseList_FiltersByVersion()
    {
        var app = await CreateAppAsync();
        await AddPackagesAsync(app.Package, "1.0.0");
        await CreateReleaseOverRestAsync(app.World, "3.0.0");
        await CreateReleaseOverRestAsync(app.World, "3.0.1");

        var project = await _api.GetAsync(_administrator, $"/api/v2/projects/{app.World.ProjectId}");
        var found = await _api.GetAsync(_administrator, $"/api/v2/releases?projectId={app.World.ProjectId}&version=3.0.0");

        project.Data!["defaultChannelId"]!.GetValue<int>().ShouldBe(app.World.ChannelId, project.Raw);
        found.Data!["items"]!.AsArray().ShouldHaveSingleItem()!["version"]!.GetValue<string>().ShouldBe("3.0.0", found.Raw);
        found.Data!["totalCount"]!.GetValue<int>().ShouldBe(1);
    }

    // The release an agent guessed is not the version the user named: the plan is blocked over /mcp, the message names the release of that version, and
    // the release list (squid_list_releases) finds the same id by version; a plan that names the matching version (padded) is not refused for its version.
    [Fact]
    public async Task APlanThatNamesAVersion_IsBlockedForAReleaseOfAnotherVersion_NamingTheRightOne_AndReadyForTheRightOne()
    {
        var app = await CreateAppAsync();
        await AddPackagesAsync(app.Package, "1.0.0");
        var first = await CreateReleaseIdAsync(app.World, "1.0.0");
        var second = await CreateReleaseIdAsync(app.World, "1.1.0");
        await using var client = await ConnectAsync();

        var found = Data(await CallAsync(client, McpTools.ListReleases, new { projectId = app.World.ProjectId, version = "1.1.0" }));
        var blocked = await CallAsync(client, McpTools.PlanDeploy, new { releaseId = first, environmentId = app.World.EnvironmentId, releaseVersion = "1.1.0" });
        var ready = await CallAsync(client, McpTools.PlanDeploy, new { releaseId = second, environmentId = app.World.EnvironmentId, releaseVersion = " 1.1.0 " });

        found["items"]!.AsArray().ShouldHaveSingleItem()!["id"]!.GetValue<int>().ShouldBe(second);
        var blocker = Data(blocked)["operations"]![0]!["blockers"]!.AsArray().ShouldHaveSingleItem()!;
        blocker["code"]!.GetValue<string>().ShouldBe(PlanIssueCodes.ReleaseVersionMismatch, Text(blocked));
        blocker["path"]!.GetValue<string>().ShouldBe("/releaseId");
        blocker["message"]!.GetValue<string>().ShouldEndWith($"is version 1.0.0, not 1.1.0; version 1.1.0 is release {second}.");
        Structured(blocked)["applyWith"].ShouldBeNull();
        Structured(blocked)["nextStep"]!.GetValue<string>().ShouldContain(McpTools.ListReleases);
        var matching = Data(ready)["operations"]![0]!;
        matching["blockers"]!.AsArray().Select(b => b!["code"]!.GetValue<string>()).ShouldNotContain(PlanIssueCodes.ReleaseVersionMismatch, "the release is the version named (the app has no target here, so another blocker may stand)");
        matching["details"]!.AsArray().Select(d => d!.GetValue<string>()).First().ShouldStartWith("Deploy release 1.1.0 of project");
    }

    // ── World ───────────────────────────────────────────────────────────────

    private sealed record App(DeliveryWorld World, string Package);

    // A project whose process has one package step deploying from the built-in feed and naming no version.
    private async Task<App> CreateAppAsync()
    {
        var name = $"mcp-release-{Guid.NewGuid():N}";
        var world = await DeliverySeed.CreateAsync(_fixture, name);
        var package = $"app-{Guid.NewGuid():N}"[..20];

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var processId = (await repository.Query<Project>(p => p.Id == world.ProjectId).SingleAsync()).DeploymentProcessId;
            var step = new DeploymentStep { ProcessId = processId, StepOrder = 1, Name = "Deploy app", StepType = "Action", Condition = "Success", StartTrigger = "", PackageRequirement = "", IsRequired = true, CreatedDate = DateTimeOffset.UtcNow };

            await repository.InsertAsync(step);
            await unitOfWork.SaveChangesAsync();

            var action = new DeploymentAction { StepId = step.Id, ActionOrder = 1, Name = "Deploy app", ActionType = SpecialVariables.ActionTypes.TentaclePackage, IsRequired = true, CreatedDate = DateTimeOffset.UtcNow };

            await repository.InsertAsync(action);
            await unitOfWork.SaveChangesAsync();
            await repository.InsertAllAsync(new List<DeploymentActionProperty> { new() { ActionId = action.Id, PropertyName = SpecialVariables.Action.PackageFeedId, PropertyValue = _feedId.ToString() }, new() { ActionId = action.Id, PropertyName = SpecialVariables.Action.PackageId, PropertyValue = package } });
            await unitOfWork.SaveChangesAsync();
        });

        return new App(world, package);
    }

    private Task AddPackagesAsync(string packageId, params string[] versions) => _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var storeId = await StoreIdAsync(repository, unitOfWork);

        await repository.InsertAllAsync(versions.Select(v => new BuiltInPackage { SpaceId = 1, FeedId = _feedId, PackageId = packageId, Version = v, FileExtension = ".zip", SizeBytes = 1, Sha256 = new string('0', 64), BlobKey = $"{packageId}/{v}", PublishedDate = DateTimeOffset.UtcNow, Source = "e2e", StoreId = storeId }).ToList());
        await unitOfWork.SaveChangesAsync();
    });

    // The package store the index rows point at: the one the database already has, or a new one.
    private static async Task<int> StoreIdAsync(IRepository repository, IUnitOfWork unitOfWork)
    {
        var existing = await repository.Query<Squid.Core.Persistence.Entities.PackageStorage.PackageStore>().FirstOrDefaultAsync();

        if (existing != null) return existing.Id;

        var store = new Squid.Core.Persistence.Entities.PackageStorage.PackageStore { Name = $"release-{Guid.NewGuid():N}", Kind = "FileSystem" };

        await repository.InsertAsync(store);
        await unitOfWork.SaveChangesAsync();

        return store.Id;
    }

    private string FeedName() => _fixture.Run<IRepository, string>(async repository => (await repository.Query<ExternalFeed>(f => f.Id == _feedId).SingleAsync()).Name).GetAwaiter().GetResult();

    private async Task CreateReleaseOverRestAsync(DeliveryWorld world, string version) => await CreateReleaseIdAsync(world, version);

    private async Task<int> CreateReleaseIdAsync(DeliveryWorld world, string version)
    {
        var release = await _api.PostAsync(_administrator, "/api/v2/releases", new { version, projectId = world.ProjectId, channelId = world.ChannelId, selectedPackages = Array.Empty<object>() });

        release.Data.ShouldNotBeNull(release.Raw);

        return release.Data["id"]!.GetValue<int>();
    }

    // ── Calls ───────────────────────────────────────────────────────────────

    private sealed record Preview(CallToolResult Result, JsonObject ApplyWith);

    private async Task<McpClient> ConnectAsync()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(_fixture.BaseAddress, McpEndpoint.Path), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = new Dictionary<string, string> { ["X-API-KEY"] = _agentKey, ["X-Space-Id"] = "1" } });

        return await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = CurrentProtocol });
    }

    private static async Task<Preview> PreviewAsync(McpClient client, object arguments)
    {
        var result = await CallAsync(client, McpTools.PlanCreateRelease, arguments);
        var applyWith = Structured(result)["applyWith"] as JsonObject ?? throw new InvalidOperationException($"no plan to apply: {Text(result)}");

        return new Preview(result, applyWith);
    }

    private static JsonObject ApplyWith(Preview plan) => (JsonObject)plan.ApplyWith.DeepClone();

    private static async Task<CallToolResult> CallAsync(McpClient client, string tool, object arguments, bool expectError = false)
    {
        var given = JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(arguments));
        var result = await client.CallToolAsync(tool, given);

        result.IsError.GetValueOrDefault().ShouldBe(expectError, $"{tool}: {Text(result)}");

        return result;
    }

    private static JsonNode Data(CallToolResult result) => Structured(result)["data"]!;

    private static JsonNode Structured(CallToolResult result) => JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private async Task SetPolicyAsync()
    {
        var set = await _api.SendAsync(_administrator, Credential.Jwt, null, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = 1, mediumRiskMode = 1 });

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
    }

    private async Task<string> CreateAgentKeyAsync(string jwt)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/users/me/api-keys") { Content = new StringContent(JsonSerializer.Serialize(new { purpose = $"mcp release e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent }), Encoding.UTF8, "application/json") };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, raw);

        return JsonNode.Parse(raw)!["data"]!["apiKey"]!.GetValue<string>();
    }

    // ── Database ────────────────────────────────────────────────────────────

    private Task<(string Version, int ChannelId, string Packages)> StoredAsync(int releaseId) => _fixture.Run<IRepository, (string, int, string)>(async repository =>
    {
        var release = await repository.Query<Squid.Core.Persistence.Entities.Deployments.Release>(r => r.Id == releaseId).SingleAsync();
        var packages = await repository.Query<ReleaseSelectedPackage>(p => p.ReleaseId == releaseId).OrderBy(p => p.Id).Select(p => p.ActionName + ":" + p.PackageReferenceName + ":" + p.Version).ToListAsync();

        return (release.Version, release.ChannelId, string.Join(",", packages));
    });

    private Task<int> CountReleasesAsync(int projectId) => _fixture.Run<IRepository, int>(repository => repository.Query<Squid.Core.Persistence.Entities.Deployments.Release>(r => r.ProjectId == projectId).CountAsync());
}
