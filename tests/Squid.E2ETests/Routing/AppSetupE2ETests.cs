using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mediator.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using Shouldly;
using Squid.Api.Mcp;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Settings.Git;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.LiveEvents;
using Squid.E2ETests.Routing.Feeds;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Constants;
using Squid.Message.Models.LiveEvents;
using Squid.UnitTests.Services.Git;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity up to the deployment: <c>api/v2/apps/setups</c> over HTTP through the production API host over a real, isolated Postgres database, and the job that continues a run in a scope of that same host, without a
/// request around it. The deployment itself is not run: no target answers, so its task is ended by the test.
/// </summary>
[Trait("Category", "E2E")]
public class AppSetupE2ETests(AppSetupE2ETests.Host fixture) : IClassFixture<AppSetupE2ETests.Host>
{
    private const string Setups = "/api/v2/apps/setups";

    private readonly DeliveryApi _api = new(fixture.Client);

    /// <summary>One package store and one server for all tests of the class.</summary>
    public sealed class Host : ApiHostE2EFixture<AppSetupE2ETests>, IAsyncLifetime
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"squid-e2e-setups-{Guid.NewGuid():N}");

        async Task IAsyncLifetime.InitializeAsync()
        {
            await InitializeAsync();
            Services.GetRequiredService<GitSourceSetting>().TrustedHosts = ["localhost"];
            await PackageFiles.UseSeededStoreAtAsync(this, _root);
            await PackageFiles.SeedPublishTargetAsync(this, "web");
        }

        async Task IAsyncLifetime.DisposeAsync()
        {
            await DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task ARun_IsStarted_Followed_AndEndsWithItsDeployment(Credential credential)
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var command = await NewAppAsync();

        var started = await _api.SendAsync(publisher, credential, 1, HttpMethod.Post, Setups, command);
        started.Status.ShouldBe(HttpStatusCode.OK, started.Raw);
        var path = $"{Setups}/{started.Data!["id"]}";
        StatusOf(started).ShouldBe("Queued");

        var second = await _api.SendAsync(publisher, credential, 1, HttpMethod.Post, Setups, command);
        second.Status.ShouldBe(HttpStatusCode.Conflict, second.Raw);
        second.Raw.ShouldContain($"run {started.Data["id"]}");

        await using var stream = await LiveHttpStream.OpenAsync(fixture.Client, LiveHttpStream.Request(new RoutingCaller(publisher.Jwt, publisher.ApiKey), $"{path}/events", credential));
        await stream.Reader.UntilAsync(r => r.Frames.Count == 1, "the first snapshot");
        await AdvanceAsync(started);
        await stream.Reader.UntilAsync(r => r.Frames.Any(f => f.Data["state"]?["taskId"] != null), "the deployment", TimeSpan.FromSeconds(2));

        var waiting = await _api.SendAsync(publisher, credential, 1, HttpMethod.Get, path);
        StatusOf(waiting).ShouldBe("Waiting", waiting.Raw);
        (await _api.SendAsync(publisher, credential, 1, HttpMethod.Get, $"/api/v2/projects/{waiting.Data!["projectId"]}")).Status.ShouldBe(HttpStatusCode.OK);

        // Nothing tells the stream that a deployment paused: it reads again by itself.
        await EndDeploymentAsync(waiting, "Paused");
        await stream.Reader.UntilAsync(r => r.Frames.Any(f => f.Data["state"]?["items"]?[1]?.ToJsonString() == """{"code":"deploy","state":"NeedsPerson","actions":["open_task","cancel"]}"""), "the deployment that needs a person", TimeSpan.FromSeconds(15));

        await EndDeploymentAsync(waiting, "Success");
        await AdvanceAsync(started);
        await stream.Reader.UntilAsync(r => r.Frames.Any(f => f.Data["state"]?["status"]?.GetValue<string>() == "Succeeded"), "the end", TimeSpan.FromSeconds(2));

        var list = await _api.SendAsync(publisher, credential, 1, HttpMethod.Get, $"{Setups}?projectId={waiting.Data["projectId"]}");
        list.Data!["items"]!.AsArray().Single()!["status"]!.GetValue<string>().ShouldBe("Succeeded");
        (await _api.SendAsync(publisher, credential, 1, HttpMethod.Get, $"{Setups}?openOnly=true")).Data!["totalCount"]!.GetValue<int>().ShouldBe(0);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task TheVariablesOfAnApp_AreListed_WithoutTheValueOfASecret(Credential credential)
    {
        const string secret = "postgres://app:hunter2@db/app";
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var app = await NewAppAsync(Program()) with { Variables = [new { Name = "DATABASE_URL", Value = secret }, new { Name = "LEVEL", Value = "info", IsSensitive = false }] };
        var started = await _api.PostAsync(publisher, Setups, app);
        started.Status.ShouldBe(HttpStatusCode.OK, started.Raw);
        await AdvanceAsync(started);
        var waiting = await _api.GetAsync(publisher, $"{Setups}/{started.Data!["id"]}");
        var path = $"/api/v2/apps/{waiting.Data!["projectId"]}/variables";

        var list = await _api.SendAsync(publisher, credential, 1, HttpMethod.Get, path);

        list.Status.ShouldBe(HttpStatusCode.OK, list.Raw);
        list.Raw.ShouldNotContain("hunter2");
        list.Data!["canEdit"]!.GetValue<bool>().ShouldBeTrue("whoever publishes an app owns it");
        list.Data["items"]!.AsArray().Select(v => (v!["name"]!.GetValue<string>(), v["value"]?.GetValue<string>(), v["isSensitive"]!.GetValue<bool>(), v["inUse"]!.GetValue<bool>())).ShouldBe([("DATABASE_URL", null, true, false), ("LEVEL", "info", false, false)]);

        await EndDeploymentAsync(waiting, "Success");
        (await _api.SendAsync(publisher, credential, 1, HttpMethod.Get, path)).Data!["items"]!.AsArray().Select(v => v!["inUse"]!.GetValue<bool>()).ShouldBe([true, true]);

        var stranger = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 2);
        (await _api.SendAsync(stranger, credential, 2, HttpMethod.Get, path)).Status.ShouldBe(HttpStatusCode.NotFound);
    }

    // Until approvals exist for it, an AI agent publishes through a plan, never by a run: it neither starts nor stops one, whatever its key may do.
    [Fact]
    public async Task AnAiAgent_StartsAndCancelsNoRun_ButMayReadIt()
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var command = await NewAppAsync();
        var started = await _api.PostAsync(publisher, Setups, command);
        var path = $"{Setups}/{started.Data!["id"]}";
        var key = await _api.PostAsync(publisher, "/api/v2/users/me/api-keys", new { purpose = "agent", kind = (int)Squid.Message.Enums.Account.ApiKeyKind.AiAgent });
        key.Status.ShouldBe(HttpStatusCode.OK, key.Raw);
        var agent = new DeliveryCaller(null, key.Data!["apiKey"]!.GetValue<string>());

        (await AsAgentAsync(HttpMethod.Post, Setups, await NewAppAsync())).ShouldBe(HttpStatusCode.Forbidden);
        (await AsAgentAsync(HttpMethod.Post, $"{path}/cancellation", new { })).ShouldBe(HttpStatusCode.Forbidden);
        (await AsAgentAsync(HttpMethod.Get, path)).ShouldBe(HttpStatusCode.OK);

        var cancelled = await _api.PostAsync(publisher, $"{path}/cancellation", new { });
        cancelled.Status.ShouldBe(HttpStatusCode.OK, cancelled.Raw);
        StatusOf(cancelled).ShouldBe("Cancelled");

        async Task<HttpStatusCode> AsAgentAsync(HttpMethod method, string to, object body = null) => (await _api.SendAsync(agent, Credential.ApiKey, 1, method, to, body)).Status;
    }

    [Fact]
    public async Task AKeyRevokedMeanwhile_PublishesNothing()
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var started = await _api.SendAsync(publisher, Credential.ApiKey, 1, HttpMethod.Post, Setups, await NewAppAsync());
        var keys = await _api.GetAsync(publisher, "/api/v2/users/me/api-keys");
        keys.Status.ShouldBe(HttpStatusCode.OK, keys.Raw);
        var items = keys.Data as JsonArray ?? keys.Data!["items"]!.AsArray();

        (await _api.SendAsync(publisher, Credential.Jwt, 1, HttpMethod.Delete, $"/api/v2/users/me/api-keys/{items.Single()!["id"]}")).Status.ShouldBe(HttpStatusCode.OK);
        await AdvanceAsync(started);

        var over = await _api.GetAsync(publisher, $"{Setups}/{started.Data!["id"]}");
        (StatusOf(over), over.Data!["resultCode"]!.GetValue<string>(), over.Data["projectId"]).ShouldBe(("Failed", "access_lost", null));
    }

    // The run ends with the very sentence the same publish answers when it is sent directly.
    [Theory]
    [InlineData("DELETE FROM project WHERE id = {0}", "ask_admin", "administrator")]
    [InlineData("DELETE FROM builtin_package WHERE package_id = (SELECT package_id FROM app_setup_run WHERE project_id = {0} LIMIT 1) AND version = '1.0.1'", "new_version", "publisher")]
    public async Task WhatPublishingRefuses_IsTheEndOfTheRun_InTheSameWords_WithWhatHelps(string meanwhile, string action, string who)
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var command = await NewAppAsync();
        var app = await _api.PostAsync(publisher, "/api/v2/apps/publish", command);
        app.Status.ShouldBe(HttpStatusCode.OK, app.Raw);
        var projectId = app.Data!["projectId"]!.GetValue<int>();
        await PushAsync(command.PackageId, "1.0.1");
        command = command with { ProjectId = projectId, Version = "1.0.1" };

        var started = await _api.PostAsync(publisher, Setups, command);
        started.Status.ShouldBe(HttpStatusCode.OK, started.Raw);
        await fixture.Run<IRepository>(r => r.Database.ExecuteSqlRawAsync(meanwhile, projectId));
        await AdvanceAsync(started);

        var direct = await _api.PostAsync(publisher, "/api/v2/apps/publish", command);
        ((int)direct.Status).ShouldBeLessThan(500, direct.Raw);
        AppSetupRun run = null;
        await fixture.Run<IRepository>(async r => run = await r.QueryNoTracking<AppSetupRun>(x => x.ProjectId == projectId).SingleAsync());
        (run.ResultCode, run.ResultDetail).ShouldBe(("refused", JsonNode.Parse(direct.Raw)!["msg"]!.GetValue<string>()));

        var help = (await _api.GetAsync(publisher, $"{Setups}/{run.Id}")).Data!["help"]!;
        (help["actions"]!.AsArray().Select(a => a!.GetValue<string>()).Single(), help["who"]!.GetValue<string>()).ShouldBe((action, who));
    }

    // Help is about the failure, not about the reader: whoever may only look reads the same, with who it is for, and may still do none of it.
    [Fact]
    public async Task WhoMayOnlyLook_ReadsWhatHelps_AndForWhom()
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var viewer = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.ProjectViewer, 1);
        var command = await NewAppAsync();
        var app = await _api.PostAsync(publisher, "/api/v2/apps/publish", command);
        app.Status.ShouldBe(HttpStatusCode.OK, app.Raw);
        await PushAsync(command.PackageId, "1.0.1");
        command = command with { ProjectId = app.Data!["projectId"]!.GetValue<int>(), Version = "1.0.1" };
        var started = await _api.PostAsync(publisher, Setups, command);
        var path = $"{Setups}/{started.Data!["id"]}";
        (await _api.GetAsync(viewer, path)).Data!.AsObject().ContainsKey("help").ShouldBeFalse("nothing failed yet");

        await fixture.Run<IRepository>(r => r.Database.ExecuteSqlRawAsync("DELETE FROM builtin_package WHERE package_id = {0} AND version = '1.0.1'", command.PackageId));
        await AdvanceAsync(started);

        var read = await _api.GetAsync(viewer, path);
        read.Status.ShouldBe(HttpStatusCode.OK, read.Raw);
        read.Data!["help"]!.ToJsonString().ShouldBe("""{"actions":["new_version"],"who":"publisher"}""");
        (await _api.PostAsync(viewer, Setups, command)).Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    // The whole way of a person who changed a step in Deploy: the next version is refused with the names, the app says what may be lost, a key cannot agree to it, and the run a person starts replaces them.
    [Fact]
    public async Task ChangedSteps_AreReplaced_OnlyAfterAPersonSaysSo()
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 1);
        var command = await NewAppAsync();
        var app = await _api.PostAsync(publisher, "/api/v2/apps/publish", command);
        app.Status.ShouldBe(HttpStatusCode.OK, app.Raw);
        var projectId = app.Data!["projectId"]!.GetValue<int>();
        await PushAsync(command.PackageId, "1.0.1");
        await ChangeScriptOfOlderPlanAsync(projectId);
        var next = command with { ProjectId = projectId, Version = "1.0.1" };

        var refused = await _api.PostAsync(publisher, "/api/v2/apps/publish", next);
        refused.Status.ShouldBe(HttpStatusCode.Conflict, refused.Raw);
        JsonNode.Parse(refused.Raw)!["errorKind"]!.GetValue<string>().ShouldBe("steps_changed_by_hand");

        var steps = await _api.GetAsync(publisher, $"/api/v2/apps/{projectId}/steps");
        steps.Status.ShouldBe(HttpStatusCode.OK, steps.Raw);
        steps.Data!["changed"]!.GetValue<bool>().ShouldBeTrue();
        refused.Raw.ShouldContain(steps.Data["sha256"]!.GetValue<string>());
        var agreed = next with { Steps = "replace", StepsSha256 = steps.Data["sha256"]!.GetValue<string>() };

        (await _api.SendAsync(publisher, Credential.ApiKey, 1, HttpMethod.Post, Setups, agreed)).Status.ShouldBe(HttpStatusCode.Conflict);
        var started = await _api.SendAsync(publisher, Credential.Jwt, 1, HttpMethod.Post, Setups, agreed);
        started.Status.ShouldBe(HttpStatusCode.OK, started.Raw);
        await AdvanceAsync(started);

        var waiting = await _api.GetAsync(publisher, $"{Setups}/{started.Data!["id"]}");
        StatusOf(waiting).ShouldBe("Waiting", waiting.Raw);
        (await _api.GetAsync(publisher, $"/api/v2/apps/{projectId}/steps")).Data!["changed"]!.GetValue<bool>().ShouldBeFalse();

        await EndDeploymentAsync(waiting, "Success");
        await AdvanceAsync(started);
    }

    // The whole way of a private repository: asked for a token, given once, the next version by the address alone, and taken away. No answer ever holds the token, and an AI agent neither gives nor removes one.
    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task ThePrivateRepository_OfAnApp_NeedsItsTokenOnce(Credential credential)
    {
        var logs = new CapturingLogSink();
        MultiplexCapturingSink.Instance.Register(logs);
        await using var git = await GitHost.StartAsync();
        var repository = git.Server.Create("private/shop", ("index.html", "one"));
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var machineId = (await NewAppAsync()).MachineId;
        var address = $"{git.Server.Url}/private/shop";
        var name = $"Shop {Guid.NewGuid():N}"[..20];

        var asked = await PublishAsync(new { name, machineId, sourceAddress = address });
        (asked.Data!["resultCode"]!.GetValue<string>(), asked.Data["help"]!["fields"]!.ToJsonString()).ShouldBe(("source_needs_token", """["accessToken","sourceAddress"]"""));

        var first = await PublishAsync(new { name, machineId, sourceAddress = address, accessToken = GitHttpsServer.Token });
        StatusOf(first).ShouldBe("Waiting", first.Raw);
        var app = $"/api/v2/apps/{first.Data!["projectId"]}";
        await EndDeploymentAsync(first, "Success");
        await AdvanceAsync(first);

        var shown = (await SendAsync(HttpMethod.Get, app)).Data!["source"]!;
        (shown["address"]!.GetValue<string>(), shown["hasAccessToken"]!.GetValue<bool>()).ShouldBe((address, true));

        repository.Commit("two", ("index.html", "two"));
        var second = await PublishAsync(new { projectId = first.Data["projectId"]!.GetValue<int>(), sourceAddress = shown["address"]!.GetValue<string>() });
        StatusOf(second).ShouldBe("Waiting", second.Raw);
        await EndDeploymentAsync(second, "Success");
        await AdvanceAsync(second);

        var key = await _api.PostAsync(publisher, "/api/v2/users/me/api-keys", new { purpose = "agent", kind = (int)Squid.Message.Enums.Account.ApiKeyKind.AiAgent });
        var agent = new DeliveryCaller(null, key.Data!["apiKey"]!.GetValue<string>());
        (await _api.SendAsync(agent, Credential.ApiKey, 1, HttpMethod.Delete, $"{app}/source/access-token")).Status.ShouldBe(HttpStatusCode.Forbidden);
        var stranger = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 2);
        (await _api.SendAsync(stranger, credential, 2, HttpMethod.Delete, $"{app}/source/access-token")).Status.ShouldNotBe(HttpStatusCode.OK);
        var viewer = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.ProjectViewer, 1);
        (await _api.GetAsync(viewer, app)).Data!.AsObject().ContainsKey("source").ShouldBeFalse("only whoever may change the app reads where it comes from");

        (await SendAsync(HttpMethod.Delete, $"{app}/source/access-token")).Status.ShouldBe(HttpStatusCode.OK);
        (await SendAsync(HttpMethod.Get, app)).Data!["source"]!["hasAccessToken"]!.GetValue<bool>().ShouldBeFalse();
        MultiplexCapturingSink.Instance.Unregister(logs);
        logs.ContainsMessage("StartAppSetupCommand").ShouldBeTrue("the log does hold the command");
        logs.ContainsMessage(GitHttpsServer.Token).ShouldBeFalse();

        async Task<DeliveryResponse> PublishAsync(object body)
        {
            var started = await SendAsync(HttpMethod.Post, Setups, body);
            started.Status.ShouldBe(HttpStatusCode.OK, started.Raw);
            await AdvanceAsync(started);

            return await SendAsync(HttpMethod.Get, $"{Setups}/{started.Data!["id"]}");
        }

        async Task<DeliveryResponse> SendAsync(HttpMethod method, string path, object body = null)
        {
            var answer = await _api.SendAsync(publisher, credential, 1, method, path, body);
            answer.Raw.ShouldNotContain(GitHttpsServer.Token);

            return answer;
        }
    }

    // An AI agent brings the next commit of a private repository online, with a key of its own and the token a person gave: a person approves one commit, and only that one is published, once.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAiAgent_PublishesTheCommitAPersonApproved(bool overMcp)
    {
        var logs = new CapturingLogSink();
        MultiplexCapturingSink.Instance.Register(logs);
        await using var git = await GitHost.StartAsync();
        var repository = git.Server.Create("private/shop", ("index.html", "one"));
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var started = await _api.PostAsync(publisher, Setups, new { name = $"Shop {Guid.NewGuid():N}"[..20], machineId = (await NewAppAsync()).MachineId, sourceAddress = $"{git.Server.Url}/private/shop", accessToken = GitHttpsServer.Token });
        await AdvanceAsync(started);
        var first = await _api.GetAsync(publisher, $"{Setups}/{started.Data!["id"]}");
        StatusOf(first).ShouldBe("Waiting", first.Raw);
        var projectId = first.Data!["projectId"]!.GetValue<int>();
        await EndDeploymentAsync(first, "Success");
        await AdvanceAsync(started);

        var key = (await _api.PostAsync(publisher, "/api/v2/users/me/api-keys", new { purpose = "agent", kind = (int)Squid.Message.Enums.Account.ApiKeyKind.AiAgent })).Data!["apiKey"]!.GetValue<string>();
        await using var client = overMcp ? await ConnectAgentAsync(key) : null;
        var agent = new DeliveryCaller(null, key);
        var two = repository.Commit("two", ("index.html", "two"));

        (await _api.SendAsync(agent, Credential.ApiKey, 1, HttpMethod.Post, $"/api/v2/apps/{projectId}/source/publish", new { seenCommit = two })).Status.ShouldBe(HttpStatusCode.PreconditionRequired, "not without a plan");

        var asked = (await PreviewAsync(null))["data"]!;
        var missing = asked["operations"]![0]!["blockers"]!.AsArray().ShouldHaveSingleItem()!;
        (missing["code"]!.GetValue<string>(), missing["field"]!.GetValue<string>(), asked["token"]).ShouldBe(("source_commit_needed", "seenCommit", null));
        missing["message"]!.GetValue<string>().ShouldContain(two);

        // Approved, and then the repository moves on.
        var (approved, details) = await ApproveAsync(two);
        details.ShouldBe([$"Publish commit {two} of {git.Server.Url}/private/shop as a new version of the app \"{await NameOfAsync()}\" (#{projectId})", "From main", "Read it with the access token Squid keeps for this app"], ignoreOrder: false, details[^1]);
        var three = repository.Commit("three", ("index.html", "three"));
        var error = (await ApplyAsync(approved))["data"]!["operations"]![0]!["errors"]!.AsArray().ShouldHaveSingleItem()!;
        error["code"]!.GetValue<string>().ShouldBe("source_commit_moved", error.ToJsonString());
        error["message"]!.GetValue<string>().ShouldContain(three);
        (await CountsAsync()).ShouldBe((1, 1), "nothing was stored or deployed");

        // The new one, and the same plan a second time.
        var (again, _) = await ApproveAsync(three);
        var published = (await ApplyAsync(again))["data"]!["operations"]![0]!;
        published["data"]!["commit"]!.GetValue<string>().ShouldBe(three, published.ToJsonString());
        (await ApplyAsync(again))["data"]!["operations"]![0]!["data"]!["deploymentId"]!.GetValue<int>().ShouldBe(published["data"]!["deploymentId"]!.GetValue<int>());
        (await CountsAsync()).ShouldBe((2, 2));

        var history = await ReadAsync<string>($"SELECT event::text AS \"Value\" FROM event WHERE project_id = {projectId} AND event::text LIKE '%PublishedCommit%'");
        history.ShouldHaveSingleItem().ShouldContain($"{three} of {git.Server.Url}/private/shop, by an AI agent for ");

        // Without the token only a person can go on.
        (await _api.SendAsync(publisher, Credential.Jwt, 1, HttpMethod.Delete, $"/api/v2/apps/{projectId}/source/access-token")).Status.ShouldBe(HttpStatusCode.OK);
        (await PreviewAsync(three))["data"]!["operations"]![0]!["blockers"]![0]!["code"]!.GetValue<string>().ShouldBe("source_needs_token");
        MultiplexCapturingSink.Instance.Unregister(logs);
        logs.ContainsMessage(GitHttpsServer.Token).ShouldBeFalse();

        Task<JsonNode> PreviewAsync(string commit) => CallAsync(McpTools.PreviewPlan, "/api/v2/plans", new { operations = Operations(commit) });

        async Task<(JsonObject Approved, List<string> Details)> ApproveAsync(string commit)
        {
            var plan = await PreviewAsync(commit);
            var apply = new JsonObject { ["operations"] = JsonSerializer.SerializeToNode(Operations(commit)), ["token"] = plan["data"]!["token"]?.GetValue<string>() ?? throw new InvalidOperationException(plan.ToJsonString()) };
            if (plan["applyWith"] is { } with) apply = with.DeepClone().AsObject();

            var unconfirmed = await ApplyAsync(apply);
            unconfirmed["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired", unconfirmed.ToJsonString());
            apply["confirmedPlanId"] = unconfirmed["data"]!["planId"]!.GetValue<string>();
            if (!overMcp) apply["confirmationMethod"] = "harness-prompt";

            return (apply, unconfirmed["data"]!["operations"]![0]!["details"]!.AsArray().Select(d => d!.GetValue<string>()).Where(d => !d.StartsWith("Deploy it to ")).ToList());
        }

        Task<JsonNode> ApplyAsync(JsonObject apply) => CallAsync(McpTools.ApplyPlan, "/api/v2/plans/apply", apply);

        object[] Operations(string commit) => [new { @ref = "publish", operationId = "App_PublishAppSource", routeValues = new { projectId }, body = commit == null ? (object)new { } : new { seenCommit = commit } }];

        async Task<JsonNode> CallAsync(string tool, string path, object arguments)
        {
            string raw;

            if (overMcp) raw = (await client.CallToolAsync(tool, JsonSerializer.SerializeToNode(arguments)!.AsObject().ToDictionary(a => a.Key, a => (object)a.Value))).StructuredContent!.Value.GetRawText();
            else raw = (await _api.SendAsync(agent, Credential.ApiKey, 1, HttpMethod.Post, path, arguments)).Raw;

            raw.ShouldNotContain(GitHttpsServer.Token);

            return JsonNode.Parse(raw)!;
        }

        async Task<string> NameOfAsync() => (await ReadAsync<string>($"SELECT name AS \"Value\" FROM project WHERE id = {projectId}")).Single();

        async Task<(int Versions, int Deployments)> CountsAsync() => ((await ReadAsync<int>($"SELECT count(*)::int AS \"Value\" FROM builtin_package WHERE package_id = (SELECT package_id FROM app_source WHERE project_id = {projectId})")).Single(), (await ReadAsync<int>($"SELECT count(*)::int AS \"Value\" FROM deployment WHERE project_id = {projectId}")).Single());
    }

    private async Task<List<T>> ReadAsync<T>(FormattableString sql)
    {
        List<T> found = null;

        await fixture.Run<SquidDbContext>(async db => found = await db.Database.SqlQuery<T>(sql).ToListAsync());

        return found;
    }

    private Task<McpClient> ConnectAgentAsync(string key)
    {
        var options = new HttpClientTransportOptions { Endpoint = new Uri(fixture.Client.BaseAddress!, McpEndpoint.Path), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = new Dictionary<string, string> { ["X-API-KEY"] = key, ["X-Space-Id"] = "1" } };

        return McpClient.CreateAsync(new HttpClientTransport(options, fixture.Client));
    }

    // The mistake is named, never the value: a refusal is written to the log and shown on the page.
    [Fact]
    public async Task ARefusedToken_IsNotRepeatedInTheAnswer()
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);

        var refused = await _api.PostAsync(publisher, Setups, new { sourceAddress = "https://github.com/acme/shop", accessToken = "hunter2 hunter2" });

        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Raw);
        refused.Raw.ShouldNotContain("hunter2");
    }

    private sealed class GitHost : IAsyncDisposable
    {
        public GitHttpsServer Server { get; } = new();

        public static async Task<GitHost> StartAsync()
        {
            var host = new GitHost();
            await host.Server.InitializeAsync();

            return host;
        }

        public async ValueTask DisposeAsync() => await Server.DisposeAsync();
    }

    // An app that is online gets its first variable. Its version was published without any, so publishing that one directly is refused; the run a person starts publishes the same files as a version of their own.
    [Fact]
    public async Task TheFirstVariable_OfAVersionThatIsPublished_NeedsNoOtherUpload()
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 1);
        var command = await NewAppAsync(Program());
        var app = await _api.PostAsync(publisher, "/api/v2/apps/publish", command);
        app.Status.ShouldBe(HttpStatusCode.OK, app.Raw);
        var again = command with { ProjectId = app.Data!["projectId"]!.GetValue<int>(), Variables = [new { name = "GREETING", value = "hello" }] };

        var refused = await _api.PostAsync(publisher, "/api/v2/apps/publish", again);
        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Raw);
        JsonNode.Parse(refused.Raw)!["errorKind"]!.GetValue<string>().ShouldBe("release_without_settings");
        var started = await _api.PostAsync(publisher, Setups, again);
        started.Status.ShouldBe(HttpStatusCode.OK, started.Raw);
        started.Data!.AsObject().ContainsKey("copiedFrom").ShouldBeFalse();
        await AdvanceAsync(started);

        var waiting = await _api.GetAsync(publisher, $"{Setups}/{started.Data!["id"]}");
        StatusOf(waiting).ShouldBe("Waiting", waiting.Raw);
        (waiting.Data!["version"]!.GetValue<string>(), waiting.Data["copiedFrom"]!.GetValue<string>()).ShouldBe(($"{command.Version}.1", command.Version));

        await EndDeploymentAsync(waiting, "Success");
        await AdvanceAsync(started);
        StatusOf(await _api.GetAsync(publisher, $"{Setups}/{started.Data["id"]}")).ShouldBe("Succeeded");
    }

    // A site has no use for variables.
    private static byte[] Program()
    {
        using var buffer = new MemoryStream();

        using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("Dockerfile").Open()))
            writer.Write("FROM busybox\nEXPOSE 8080\n");

        return buffer.ToArray();
    }

    private Task ChangeScriptOfOlderPlanAsync(int projectId) => fixture.Run<IRepository>(async repository =>
    {
        await repository.Database.ExecuteSqlAsync($"UPDATE project SET json = replace(json, substring(json from '\"planHash\":\"([0-9a-f]+)\"'), 'older') WHERE id = {projectId}");
        await repository.Database.ExecuteSqlAsync($"UPDATE deployment_action_property SET property_value = property_value || ' # mine' WHERE property_name = 'Squid.Action.Script.ScriptBody' AND action_id IN (SELECT a.id FROM deployment_action a JOIN deployment_step s ON s.id = a.step_id JOIN project p ON p.deployment_process_id = s.process_id WHERE p.id = {projectId})");
    });

    [Theory]
    [InlineData("nobody")]
    [InlineData("another person")]
    [InlineData("of another space")]
    public async Task WhoMayNotReadTheRun_IsAnsweredTheSameByItsStream(string who)
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var path = $"{Setups}/{(await _api.PostAsync(publisher, Setups, await NewAppAsync())).Data!["id"]}";
        var caller = who switch
        {
            "nobody" => new DeliveryCaller("none", "none"),
            "another person" => await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1),
            _ => await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 2)
        };

        var read = await _api.GetAsync(caller, path);
        var stream = await _api.GetAsync(caller, $"{path}/events");
        var cancel = await _api.PostAsync(caller, $"{path}/cancellation", new { });

        read.Status.ShouldNotBe(HttpStatusCode.OK, read.Raw);
        (stream.Status, stream.Code).ShouldBe((read.Status, read.Code), stream.Raw);
        cancel.Status.ShouldNotBe(HttpStatusCode.OK, cancel.Raw);
    }

    private static string StatusOf(DeliveryResponse run) => run.Data!["status"]!.GetValue<string>();

    // As the queued job: no request, so the server itself.
    private async Task AdvanceAsync(DeliveryResponse run)
    {
        await using var scope = fixture.Services.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<IMediator>().SendAsync<SweepAppSetupsCommand, SweepAppSetupsResponse>(new SweepAppSetupsCommand());
        await scope.ServiceProvider.GetRequiredService<IMediator>().SendAsync<AdvanceAppSetupCommand, AdvanceAppSetupResponse>(new AdvanceAppSetupCommand { SetupId = run.Data!["id"]!.GetValue<int>() });
    }

    private Task EndDeploymentAsync(DeliveryResponse run, string state)
    {
        var taskId = run.Data!["taskId"]!.GetValue<int>();

        return fixture.Run<IRepository>(repository => repository.ExecuteUpdateAsync<ServerTask>(t => t.Id == taskId, s => s.SetProperty(t => t.State, state), CancellationToken.None));
    }

    private sealed record AppBody(string Name, int MachineId, string PackageId, string Version, int? ProjectId = null, string Steps = null, string StepsSha256 = null, object[] Variables = null);

    private async Task<AppBody> NewAppAsync(byte[] files = null)
    {
        var packageId = $"Setup-{Guid.NewGuid():N}"[..20];
        var machineId = 0;

        await PushAsync(packageId, "1.0.0", files);
        await fixture.Run<IRepository>(async repository => machineId = await repository.QueryNoTracking<Machine>(m => m.Name == "web").Select(m => m.Id).SingleAsync());

        return new AppBody(packageId, machineId, packageId, "1.0.0");
    }

    private Task PushAsync(string packageId, string version, byte[] files = null)
    {
        var bytes = files ?? PackageFiles.Zip($"shop {version}");

        return fixture.Run<IBuiltInPackagePushService>(push => push.PushAsync(new PushBuiltInPackageCommand { SpaceId = 1, FileName = $"{packageId}.{version}.zip", Version = version, Content = new MemoryStream(bytes), DeclaredSizeBytes = bytes.Length }, CancellationToken.None));
    }
}
