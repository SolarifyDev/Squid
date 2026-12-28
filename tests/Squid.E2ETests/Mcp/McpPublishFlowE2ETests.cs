using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autofac;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;
using Shouldly;
using Squid.Api.Mcp;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.E2ETests.Deployments.Publishing;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.E2ETests.Routing.Feeds;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Deployments.Execution;
using Xunit;

namespace Squid.E2ETests.Mcp;

/// <summary>
/// High fidelity up to the target, as an agent publishes an app with no UI: an AI-agent key in the default space drives the built-in MCP endpoint with the
/// official ModelContextProtocol C# client against the production API host on real Kestrel (free loopback port) over a real, isolated Postgres database and a
/// real FileSystem package store. It asks for an upload ticket (a Low direct change), uploads a real static-site zip with the returned curl command (plain HTTP
/// when curl is missing), reads the recipe recommendations, previews the publish (a High plan whose rich preview and details say what it creates), is refused
/// until a person confirms (the resend path), applies it, and the deployment task it started runs through the real deployment pipeline (real acquisition from
/// the built-in feed, real variable substitution, real Tentacle renderer) to a terminal state that squid_wait_task reports. Only the Tentacle itself is a capture
/// (as in <see cref="PublishPipelineE2ETests"/>): what it would have run is asserted, not run. Refusals: a ReadOnly space, a version never uploaded, an unknown
/// recipe, each a blocker under its stable code with nothing to apply and nothing written. A Dockerfile app goes to an environment whose only target is a
/// Kubernetes agent: the recommendations for that environment put the Kubernetes recipe first with its image input, the publish preview shows the containers
/// step, and the deployment runs it through the real Kubernetes containers handler and agent transport with the image the agent pushed, named for the project and
/// environment, in the agent's own namespace (captured, not run).
/// </summary>
[Trait("Category", "McpE2E")]
[Collection(PublishCollections.Pipeline)]
public class McpPublishFlowE2ETests : IClassFixture<McpPublishFlowE2ETests.PublishingHost>, IClassFixture<BuiltInPackageCanonicalRoutesE2ETests.StoreRoot>, IAsyncLifetime
{
    private const string CurrentProtocol = "2026-07-28";
    private const string Policy = "/api/v2/spaces/agent-policy";
    private const string InstallDir = "/opt/squid/apps/acme/1.0.0";

    private readonly PublishingHost _fixture;
    private readonly BuiltInPackageCanonicalRoutesE2ETests.StoreRoot _store;
    private readonly DeliveryApi _api;

    private string _agentKey;
    private DeliveryCaller _administrator;
    private DeliveryWorld _world;
    private string _worldName;
    private string _role;
    private int _lifecycleId;
    private int _projectGroupId;

    public McpPublishFlowE2ETests(PublishingHost fixture, BuiltInPackageCanonicalRoutesE2ETests.StoreRoot store)
    {
        _fixture = fixture;
        _store = store;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        if (!_store.Configured) await PackageFiles.UseSeededStoreAtAsync(_fixture, _store.Path);

        _store.Configured = true;

        var owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);

        _agentKey = await CreateAgentKeyAsync(owner.Jwt);
        _administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        _worldName = $"mcp-publish-{Guid.NewGuid():N}";
        _world = await DeliverySeed.CreateAsync(_fixture, _worldName);
        _role = $"web-{Guid.NewGuid():N}"[..16];

        _lifecycleId = int.Parse(await CountAsync($"SELECT lifecycle_id::text FROM project WHERE id = {_world.ProjectId}"));
        _projectGroupId = int.Parse(await CountAsync($"SELECT project_group_id::text FROM project WHERE id = {_world.ProjectId}"));

        await AddTargetAsync(_world.EnvironmentId, _role);
        await SetPolicyAsync(1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ── The flow ────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnAgent_UploadsRecommendsPlansConfirmsAndAppliesAPublish_AndTheDeploymentItStartedRunsToSuccess()
    {
        await using var client = await ConnectAsync();
        var packageId = Unique("Acme.Publish");
        var file = PackageFiles.Zip(packageId);

        // Uploading
        var ticket = Data(await CallAsync(client, McpTools.PreparePackageUpload, new { packageId, version = "1.0.0", sizeBytes = file.LongLength, sha256 = Sha(file), spaceId = 1 }));

        (await UploadAsync(ticket, file))["data"]!["package"]!["version"]!.GetValue<string>().ShouldBe("1.0.0");

        // Detecting steps
        var recommended = Data(await CallAsync(client, McpTools.RecommendRecipes, new { packageId, version = "1.0.0", spaceId = 1 }));
        var best = recommended["selection"]!["candidates"]![0]!;

        recommended["inspected"]!.GetValue<bool>().ShouldBeTrue();
        recommended["facts"]!["values"]!["marker.index-html"]!.GetValue<string>().ShouldBe("true");
        (best["kind"]!.GetValue<string>(), best["inputs"]![0]!["name"]!.GetValue<string>(), best["inputs"]![0]!["type"]!.GetValue<string>()).ShouldBe(("static-site", "hostPort", "TcpPort"));

        // The plan
        var plan = await PreviewAsync(client, PublishArguments(packageId, "1.0.0"));
        var operation = Data(plan.Result)["operations"]![0]!;
        var rich = operation["rich"]!;

        (Data(plan.Result)["risk"]!.GetValue<string>(), Data(plan.Result)["requiresConfirmation"]!.GetValue<bool>(), operation["completeness"]!.GetValue<string>()).ShouldBe(("High", true, "Rich"));
        (rich["project"]!["isNew"]!.GetValue<bool>(), rich["project"]!["name"]!.GetValue<string>(), rich["process"]!.GetValue<string>()).ShouldBe((true, packageId, "Create"));
        rich["steps"]!.AsArray().Select(s => s!["actionTypeName"]!.GetValue<string>()).ShouldBe(["Deploy a Package", "Run a Script"]);
        (rich["release"]!["isNew"]!.GetValue<bool>(), rich["deployment"]!["environmentName"]!.GetValue<string>(), rich["deployment"]!["targets"]![0]!.GetValue<string>()).ShouldBe((true, $"{_worldName}-environment", $"target-{_role}"));
        operation["details"]!.AsArray().Select(d => WithoutScriptSize(d!.GetValue<string>())).ShouldBe(ExpectedDetails(packageId));
        (await CountAsync($"SELECT count(*)::text FROM project WHERE name = '{packageId}'")).ShouldBe("0", "a preview creates nothing");

        // Confirming: the agent shows the summary and resends with the plan id
        var unconfirmed = await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan), expectError: true);
        var planId = Structured(unconfirmed)["data"]!["planId"]!.GetValue<string>();

        Structured(unconfirmed)["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired");
        Text(unconfirmed).ShouldContain($"1. Publish a built-in package as an app: create its project and release, then deploy it. (BuiltInPackage_PublishPackage, High risk)\n   - {ExpectedDetails(packageId)[0]}\n   - {ExpectedDetails(packageId)[1]}\n", Case.Sensitive, Text(unconfirmed));
        (await CountAsync($"SELECT count(*)::text FROM project WHERE name = '{packageId}'")).ShouldBe("0", "nothing runs before a person confirms");

        // Creating the deployment
        var applied = await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan, planId));
        var published = Data(applied)["operations"]![0]!["data"]!;
        var taskId = published["taskId"]!.GetValue<int>();

        Data(applied)["status"]!.GetValue<string>().ShouldBe("Applied", Text(applied));
        Structured(applied)["nextStep"]!.GetValue<string>().ShouldContain("squid_wait_task");
        published["projectCreated"]!.GetValue<bool>().ShouldBeTrue();
        (await CountAsync($"SELECT count(*)::text FROM release r JOIN project p ON p.id = r.project_id WHERE p.name = '{packageId}' AND r.version = '1.0.0'")).ShouldBe("1");

        // Progress
        var requests = await RunDeploymentAsync(taskId);
        var progress = await CallAsync(client, McpTools.WaitTask, new { taskId, waitSeconds = 1 });
        var task = Data(progress);

        (task["state"]!.GetValue<string>(), task["isCompleted"]!.GetValue<bool>()).ShouldBe(("Success", true), task.ToJsonString());
        Structured(progress)["nextStep"]!.GetValue<string>().ShouldStartWith("The task finished: Success.");
        requests.Select(r => r.CalamariCommand ?? "script").ShouldBe(["deploy-package", "script"], "one request per step: extract the package, then serve it");
        requests[1].ScriptBody.ShouldContain("SITE_SUB_PATH='site/dist'");
        requests[1].ScriptBody.ShouldNotContain("#{", Case.Sensitive, "every variable is substituted before the target gets the script");
    }

    // ── A Dockerfile app on Kubernetes ──────────────────────────────────────

    [Fact]
    public async Task AnAgent_PublishesADockerfileApp_ToAKubernetesAgent_WithTheImageItPushed_AndTheContainersStepRunsIt()
    {
        await using var client = await ConnectAsync();
        var packageId = Unique("Acme.Kube");
        var file = DockerfileZip();
        var role = $"k8s-{Guid.NewGuid():N}"[..16];

        await DisableTargetAsync($"target-{_role}");
        await AddKubernetesAgentAsync(_world.EnvironmentId, role);
        await UploadAsync(Data(await CallAsync(client, McpTools.PreparePackageUpload, new { packageId, version = "1.0.0", sizeBytes = file.LongLength, sha256 = Sha(file), spaceId = 1 })), file);

        // Recommending for the environment
        var recommended = await CallAsync(client, McpTools.RecommendRecipes, new { packageId, version = "1.0.0", environmentId = _world.EnvironmentId, spaceId = 1 });
        var candidates = Data(recommended)["selection"]!["candidates"]!.AsArray();
        var best = candidates[0]!;

        (best["kind"]!.GetValue<string>(), best["runsInEnvironment"]!.GetValue<bool>(), best["actionTypes"]![0]!.GetValue<string>()).ShouldBe(("kubernetes-containers", true, "Squid.KubernetesDeployContainers"));
        (best["inputs"]![0]!["name"]!.GetValue<string>(), best["inputs"]![0]!["type"]!.GetValue<string>()).ShouldBe(("image", "ContainerImage"));
        candidates.Select(c => (c!["kind"]!.GetValue<string>(), c["runsInEnvironment"]!.GetValue<bool>())).ShouldBe([("kubernetes-containers", true), ("dockerfile", false)]);
        candidates[1]!["environmentMismatch"]!.GetValue<string>().ShouldEndWith("has only KubernetesAgent targets.");
        Structured(recommended)["nextStep"]!.GetValue<string>().ShouldStartWith("Publish with squid_plan_publish, recipeKind \"kubernetes-containers\" and inputs image: The image built from the package's Dockerfile");

        // The Docker host recipe, the best score, is refused there before anything is written, naming the one that runs
        var arguments = PublishArguments(packageId, "1.0.0");

        arguments["targetRoles"] = new JsonArray(role);

        var refused = Structured(await CallAsync(client, McpTools.PlanPublish, arguments));
        var blocker = refused["data"]!["operations"]![0]!["blockers"]!.AsArray().Single()!;

        refused["applyWith"].ShouldBeNull();
        (blocker["code"]!.GetValue<string>(), blocker["message"]!.GetValue<string>()).ShouldBe(("RecipeTargetMismatch", "The recipe 'dockerfile' runs on Ssh, TentacleListening, TentaclePolling targets, but the enabled targets this publish deploys to in environment " + _world.EnvironmentId + " are KubernetesAgent. The recipe 'kubernetes-containers' runs there: publish with recipeKind 'kubernetes-containers'."), refused.ToJsonString());

        // The plan
        arguments["recipeKind"] = "kubernetes-containers";
        arguments["inputs"] = new JsonObject { ["image"] = PushedImage };

        var plan = await PreviewAsync(client, arguments);
        var operation = Data(plan.Result)["operations"]![0]!;
        var step = operation["rich"]!["steps"]!.AsArray().Single()!;

        (step["name"]!.GetValue<string>(), step["actionType"]!.GetValue<string>(), step["actionTypeName"]!.GetValue<string>()).ShouldBe(("Deploy to Kubernetes", "Squid.KubernetesDeployContainers", "Configure and apply Kubernetes resources"));
        step["properties"]!["Squid.Action.KubernetesContainers.Containers"]!.GetValue<string>().ShouldBe("""[{"Name":"squid-acme-kube","Image":"#{Squid.Publish.Input.image | JsonEscape}","Ports":[{"key":"http","value":"8080","option":"TCP"}]}]""".Replace("squid-acme-kube", ContainerName(packageId)));
        operation["rich"]!["inputs"]!["image"]!.GetValue<string>().ShouldBe(PushedImage);
        operation["details"]!.AsArray().Select(d => d!.GetValue<string>()).ShouldContain($"Set image = {PushedImage} for {_worldName}-environment");

        // Confirming and applying
        var planId = Structured(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan), expectError: true))["data"]!["planId"]!.GetValue<string>();
        var applied = await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan, planId));
        var published = Data(applied)["operations"]![0]!["data"]!;
        var taskId = published["taskId"]!.GetValue<int>();

        // The deployment: one request to the Kubernetes agent, whose manifests run the image the agent pushed
        var request = (await RunDeploymentAsync(taskId)).ShouldHaveSingleItem();
        var manifests = string.Join("\n---\n", request.DeploymentFiles.ToLegacyDictionary().Values.Select(Encoding.UTF8.GetString));

        Data(await CallAsync(client, McpTools.WaitTask, new { taskId, waitSeconds = 1 }))["state"]!.GetValue<string>().ShouldBe("Success");
        request.Machine.Name.ShouldBe($"agent-{role}");
        manifests.ShouldContain(PushedImage);
        manifests.ShouldContain("kind: Service");
        manifests.ShouldContain($"name: \"{ContainerName(packageId)}-p{published["projectId"]!.GetValue<int>()}-e{_world.EnvironmentId}\"", Case.Sensitive, "the workload is named per project and environment");
        manifests.ShouldContain("namespace: \"team-a\"", Case.Sensitive, "no namespace input: the agent's own namespace");
        manifests.ShouldNotContain("#{", Case.Sensitive, "the image input is substituted before the agent gets the manifests");
    }

    // ── Refusals ────────────────────────────────────────────────────────────

    [Fact]
    public async Task InAReadOnlySpace_TheRecommendationsStillRead_ButThePublishPlanIsBlocked_AndOffersNothingToApply()
    {
        await using var client = await ConnectAsync();
        var packageId = await UploadedPackageAsync(client);

        try
        {
            await SetPolicyAsync(2);

            Data(await CallAsync(client, McpTools.RecommendRecipes, new { packageId, version = "1.0.0", spaceId = 1 }))["inspected"]!.GetValue<bool>().ShouldBeTrue();

            var blocked = Structured(await CallAsync(client, McpTools.PlanPublish, PublishArguments(packageId, "1.0.0")));

            blocked["applyWith"].ShouldBeNull();
            blocked["data"]!["operations"]![0]!["blockers"]![0]!["code"]!.GetValue<string>().ShouldBe("AiAgentWritesDisabled");
        }
        finally
        {
            await SetPolicyAsync(1);
        }

        (await CountAsync($"SELECT count(*)::text FROM project WHERE name = '{packageId}'")).ShouldBe("0");
    }

    [Theory]
    [InlineData("9.9.9", null, "PackageNotFound")]
    [InlineData("1.0.0", "kubernetes", "RecipeUnknown")]
    public async Task AMissingPackageOrAnUnknownRecipe_IsABlockerUnderItsCode_WithNothingToApply(string version, string recipeKind, string code)
    {
        await using var client = await ConnectAsync();
        var packageId = await UploadedPackageAsync(client);
        var arguments = PublishArguments(packageId, version);

        if (recipeKind != null) arguments["recipeKind"] = recipeKind;

        var blocked = Structured(await CallAsync(client, McpTools.PlanPublish, arguments));
        var blocker = blocked["data"]!["operations"]![0]!["blockers"]!.AsArray().Single()!;

        blocked["applyWith"].ShouldBeNull();
        blocker["code"]!.GetValue<string>().ShouldBe(code, blocked.ToJsonString());
        blocked["nextStep"]!.GetValue<string>().ShouldContain("blockers");
        (await CountAsync($"SELECT count(*)::text FROM project WHERE name = '{packageId}'")).ShouldBe("0");
    }

    // What the preview found and a person confirmed is what runs: a target added for the role after the preview drifts the plan, and nothing is created.
    [Fact]
    public async Task ATargetAddedAfterTheConfirmedPreview_DriftsThePlan_AndANewPreviewApplies()
    {
        await using var client = await ConnectAsync();
        var packageId = await UploadedPackageAsync(client);
        var plan = await PreviewAsync(client, PublishArguments(packageId, "1.0.0"));
        var planId = Structured(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan), expectError: true))["data"]!["planId"]!.GetValue<string>();

        await AddTargetAsync(_world.EnvironmentId, _role, $"late-{Guid.NewGuid():N}"[..12]);

        var drifted = await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan, planId), expectError: true);

        Structured(drifted)["errorKind"]!.GetValue<string>().ShouldBe("PlanDrifted", Text(drifted));
        Structured(drifted)["nextStep"]!.GetValue<string>().ShouldBe(McpNextSteps.PreviewAgain);
        (await CountAsync($"SELECT count(*)::text FROM project WHERE name = '{packageId}'")).ShouldBe("0");

        var again = await PreviewAsync(client, PublishArguments(packageId, "1.0.0"));

        Data(again.Result)["operations"]![0]!["rich"]!["deployment"]!["targets"]!.AsArray().Count.ShouldBe(2);
    }

    [Fact]
    public async Task AVersionNeverUploaded_IsNotFound_ForTheRecommendations()
    {
        await using var client = await ConnectAsync();

        var missing = await CallAsync(client, McpTools.RecommendRecipes, new { packageId = Unique("Acme.Missing"), version = "1.0.0", spaceId = 1 }, expectError: true);

        Structured(missing)["code"]!.GetValue<int>().ShouldBe(404);
    }

    // ── The deployment ──────────────────────────────────────────────────────

    // The queued deployment run by the real executor of this fixture's container (the API host's job server is off): the Tentacle answers the deploy-package
    // step with the output variable Calamari would print, and every request is captured.
    private async Task<List<ScriptExecutionRequest>> RunDeploymentAsync(int taskId)
    {
        _fixture.ExecutionCapture.Clear();
        _fixture.ExecutionCapture.ResultFactory = request => request.CalamariCommand == "deploy-package" ? new ScriptExecutionResult { Success = true, LogLines = [$"##squid[setVariable name='Squid.Action.Package.InstallationDirectoryPath' value='{InstallDir}']"] } : new ScriptExecutionResult { Success = true };

        await _fixture.Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None)).WaitAsync(TimeSpan.FromMinutes(3));

        var requests = _fixture.ExecutionCapture.CapturedRequests.ToList();
        var deploymentId = int.Parse(await CountAsync($"SELECT id::text FROM deployment WHERE task_id = {taskId}"));
        var acquired = PackageAcquisitionServiceExtensions.BuildPackageStoragePath(deploymentId);

        if (Directory.Exists(acquired)) Directory.Delete(acquired, recursive: true);

        return requests;
    }

    // ── Calls ───────────────────────────────────────────────────────────────

    private string[] ExpectedDetails(string packageId) =>
    [
        $"Package {packageId} 1.0.0, recipe static-site",
        $"Create project \"{packageId}\"",
        "Create a process of 2 steps:",
        $"Step 1 \"Deploy package\" (new): Deploy a Package, package {packageId}, Squid.Action.Package.InstallationDirectoryMode=Versioned, Squid.Action.Package.RunPackageScripts=False",
        "Step 2 \"Serve site\" (new): Run a Script, Squid.Action.Script.ScriptBody=(script, N lines), Squid.Action.Script.Syntax=Bash",
        $"Set hostPort = 18080 for {_worldName}-environment",
        $"Set healthPath =  for {_worldName}-environment",
        "Create release 1.0.0 with the process above",
        $"Deploy to {_worldName}-environment (#{_world.EnvironmentId}) on target-{_role} (roles {_role})"
    ];

    // A script is shown by its size, which follows the embedded template: the number is not what these lines pin.
    private static string WithoutScriptSize(string line) => System.Text.RegularExpressions.Regex.Replace(line, @"\(script, \d+ lines\)", "(script, N lines)");

    private JsonObject PublishArguments(string packageId, string version) => new()
    {
        ["packageId"] = packageId,
        ["version"] = version,
        ["environmentId"] = _world.EnvironmentId,
        ["targetRoles"] = new JsonArray(_role),
        ["inputs"] = new JsonObject { ["hostPort"] = "18080" },
        ["lifecycleId"] = _lifecycleId,
        ["projectGroupId"] = _projectGroupId,
        ["spaceId"] = 1
    };

    private async Task<string> UploadedPackageAsync(McpClient client)
    {
        var packageId = Unique("Acme.Refused");
        var file = PackageFiles.Zip(packageId);
        var ticket = Data(await CallAsync(client, McpTools.PreparePackageUpload, new { packageId, version = "1.0.0", sizeBytes = file.LongLength, sha256 = Sha(file), spaceId = 1 }));

        await UploadAsync(ticket, file);

        return packageId;
    }

    // The returned curl command as an agent's shell runs it (the file at a path with a space); a plain HTTP POST of the raw body where curl is missing.
    private static async Task<JsonNode> UploadAsync(JsonNode ticket, byte[] file)
    {
        if (!CurlIsInstalled()) return await PostAsync(ticket["uploadUrl"]!.GetValue<string>(), file);

        var folder = Path.Combine(Path.GetTempPath(), $"squid e2e publish {Guid.NewGuid():N}");
        var path = Path.Combine(folder, "site build.zip");

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(path, file);

        try
        {
            var (exitCode, output) = await RunShellAsync(ticket["curl"]!.GetValue<string>().Replace(PackageUploadUrls.FilePlaceholder, path));

            exitCode.ShouldBe(0, output);

            return JsonNode.Parse(output)!;
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task<JsonNode> PostAsync(string url, byte[] file)
    {
        using var http = new HttpClient();
        using var response = await http.PostAsync(url, new ByteArrayContent(file));
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, raw);

        return JsonNode.Parse(raw)!;
    }

    private static bool CurlIsInstalled() => !OperatingSystem.IsWindows() && (File.Exists("/usr/bin/curl") || File.Exists("/bin/curl") || File.Exists("/usr/local/bin/curl"));

    private static async Task<(int ExitCode, string Output)> RunShellAsync(string command)
    {
        using var process = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", command]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();

        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));

        return (process.ExitCode, process.ExitCode == 0 ? output : $"curl failed ({process.ExitCode}); run the command by hand to see why: {error}{output}");
    }

    private sealed record Preview(CallToolResult Result, JsonObject ApplyWith);

    private async Task<McpClient> ConnectAsync()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(_fixture.BaseAddress, McpEndpoint.Path), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = new Dictionary<string, string> { ["X-API-KEY"] = _agentKey, ["X-Space-Id"] = "1" } });

        return await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = CurrentProtocol });
    }

    private static async Task<Preview> PreviewAsync(McpClient client, object arguments)
    {
        var result = await CallAsync(client, McpTools.PlanPublish, arguments);
        var applyWith = Structured(result)["applyWith"] as JsonObject ?? throw new InvalidOperationException($"{McpTools.PlanPublish} issued no plan to apply: {Text(result)}");

        return new Preview(result, applyWith);
    }

    private static JsonObject ApplyWith(Preview plan, string confirmedPlanId = null)
    {
        var arguments = (JsonObject)plan.ApplyWith.DeepClone();

        if (confirmedPlanId != null) arguments["confirmedPlanId"] = confirmedPlanId;

        return arguments;
    }

    private static async Task<CallToolResult> CallAsync(McpClient client, string tool, object arguments, bool expectError = false)
    {
        var given = JsonSerializer.Deserialize<Dictionary<string, object>>(arguments is JsonNode node ? node.ToJsonString() : JsonSerializer.Serialize(arguments));
        var result = await client.CallToolAsync(tool, given);

        result.IsError.GetValueOrDefault().ShouldBe(expectError, $"{tool}: {Text(result)}");

        return result;
    }

    private static JsonNode Data(CallToolResult result) => Structured(result)["data"]!;

    private static JsonNode Structured(CallToolResult result) => JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string Unique(string prefix) => $"{prefix}.{Guid.NewGuid():N}"[..(prefix.Length + 13)];

    private const string PushedImage = "registry.example.com/acme/kube:1.0.0";

    // The name the recipe gives the workload: squid- and the package id slugged.
    private static string ContainerName(string packageId) => Squid.Core.Services.Publishing.Recipes.ContainerAppPlan.ContainerNameBase(packageId);

    // A Dockerfile app whose bytes depend on nothing: fixed entry times, no compression.
    private static byte[] DockerfileZip()
    {
        using var buffer = new MemoryStream();

        using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in new[] { ("Dockerfile", "FROM busybox\nEXPOSE 8080\n"), ("app.txt", "hello") })
            {
                var entry = zip.CreateEntry(name, System.IO.Compression.CompressionLevel.NoCompression);

                entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

                using var stream = entry.Open();

                stream.Write(Encoding.UTF8.GetBytes(content));
            }
        }

        return buffer.ToArray();
    }

    // ── Seeding ─────────────────────────────────────────────────────────────

    private Task AddKubernetesAgentAsync(int environmentId, string role) => _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var name = $"agent-{role}";

        await repository.InsertAsync(new Machine { Name = name, Slug = name, Roles = DeploymentTargetFinder.SerializeRoles([role]), EnvironmentIds = DeploymentTargetFinder.SerializeIds([environmentId]), SpaceId = 1, Endpoint = $$"""{"CommunicationStyle":"KubernetesAgent","SubscriptionId":"sub-{{name}}","Thumbprint":"MCP-K8S-{{name}}","Namespace":"team-a"}""" });
        await unitOfWork.SaveChangesAsync();
    });

    private Task DisableTargetAsync(string name) => _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var machine = await repository.Query<Machine>(m => m.Name == name).SingleAsync();

        machine.IsDisabled = true;

        await unitOfWork.SaveChangesAsync();
    });

    private Task AddTargetAsync(int environmentId, string role, string name = null) => _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        name ??= $"target-{role}";

        await repository.InsertAsync(new Machine { Name = name, Slug = name, Roles = DeploymentTargetFinder.SerializeRoles([role]), EnvironmentIds = DeploymentTargetFinder.SerializeIds([environmentId]), SpaceId = 1, Endpoint = $$"""{"CommunicationStyle":"TentaclePolling","SubscriptionId":"sub-{{name}}","Thumbprint":"MCP-PUBLISH-{{name}}"}""" });
        await unitOfWork.SaveChangesAsync();
    });

    private async Task SetPolicyAsync(int access)
    {
        var set = await _api.SendAsync(_administrator, Credential.Jwt, null, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = access, mediumRiskMode = 1 });

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
    }

    private async Task<string> CreateAgentKeyAsync(string jwt)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/users/me/api-keys") { Content = new StringContent(JsonSerializer.Serialize(new { purpose = $"mcp publish e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent }), Encoding.UTF8, "application/json") };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, raw);

        return JsonNode.Parse(raw)!["data"]!["apiKey"]!.GetValue<string>();
    }

    private Task<string> CountAsync(string sql) => _fixture.Run<SquidDbContext, string>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return (await command.ExecuteScalarAsync())?.ToString();
    });

    /// <summary>The Kestrel API host of this class, whose own container runs a queued deployment with the capturing Tentacle.</summary>
    public sealed class PublishingHost : KestrelApiHostE2EFixture<McpPublishFlowE2ETests>
    {
        public CapturingExecutionStrategy ExecutionCapture { get; } = new();

        protected override void RegisterOverrides(ContainerBuilder builder, IConfiguration configuration)
        {
            base.RegisterOverrides(builder, configuration);

            builder.Register(ctx => new CapturingTransportRegistry(ctx.Resolve<IEnumerable<IDeploymentTransport>>(), ExecutionCapture)).As<ITransportRegistry>().InstancePerLifetimeScope();
        }
    }
}
