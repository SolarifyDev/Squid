using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.AspNetCore;
using Squid.Api.Mcp;
using Squid.Core.Services.AiAgents;
using Squid.Core.Settings.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Squid.Message.Enums.AiAgents;

namespace Squid.UnitTests.Mcp;

/// <summary>
/// The pinned surface of the MCP endpoint: its path, stateless mode, settings defaults and tool names (installed plugins and skills depend on
/// every one of them), and the facts each tool derives rather than declares: annotations from the kind of call it sends, its input schema from
/// its canonical operation.
/// </summary>
public class McpToolTableTests
{
    private readonly McpTestHost _host = new();

    [Fact]
    public void ThePath_IsPinned() => McpEndpoint.Path.ShouldBe("/mcp");

    [Fact]
    public void TheTransport_IsStateless_SetExplicitly()
    {
        var options = new HttpServerTransportOptions { SessionMode = HttpServerSessionMode.Stateful };

        McpEndpoint.ConfigureTransport(options);

        options.SessionMode.ShouldBe(HttpServerSessionMode.Stateless);
    }

    [Fact]
    public void TheSettings_HaveTheirCodeDefaults()
    {
        var setting = new McpSetting();

        setting.MaxResultChars.ShouldBe(60_000);
        setting.SearchLimit.ShouldBe(20);
        setting.LogTailLines.ShouldBe(200);
        setting.StepTypeLimit.ShouldBe(100);
    }

    [Fact]
    public void TheToolNames_ArePinned()
    {
        McpTools.All.Select(t => t.Name).ShouldBe(["squid_get_context", "squid_search_operations", "squid_describe_operation", "squid_call_read", "squid_preview_plan", "squid_apply_plan", "squid_list_projects", "squid_list_environments", "squid_list_releases", "squid_list_targets", "squid_get_task", "squid_get_task_log", "squid_wait_task", "squid_wait_upgrade", "squid_wait_import", "squid_list_interruptions", "squid_list_step_types", "squid_describe_step_type", "squid_describe_resource_type", "squid_plan_create_project", "squid_plan_create_release", "squid_plan_deploy", "squid_prepare_package_upload", "squid_prepare_app_upload", "squid_wait_upload", "squid_recommend_recipes", "squid_plan_enroll_target", "squid_plan_publish", "squid_list_triggers", "squid_plan_create_trigger", "squid_list_project_trigger_types", "squid_describe_project_trigger_type"]);
    }

    [Fact]
    public void TheToolNames_AreUniqueAndPrefixed()
    {
        McpTools.All.Select(t => t.Name).Distinct().Count().ShouldBe(McpTools.All.Count);
        McpTools.All.ShouldAllBe(t => Regex.IsMatch(t.Name, "^squid_[a-z_]{1,40}$"));
        McpTools.All.ShouldAllBe(t => !string.IsNullOrWhiteSpace(t.Title));
    }

    // Every tool reads (a plan preview is a read), except the apply of a plan and the two Low changes whose answer (a one-time upload URL) only a direct call hands back.
    [Fact]
    public void EveryTool_SendsARead_ExceptTheApplyOfAPlan_AndTheUploadTickets()
    {
        McpTools.All.Where(t => t.Name is not (McpTools.ApplyPlan or McpTools.PreparePackageUpload or McpTools.PrepareAppUpload)).ShouldAllBe(t => t.Kind == AgentCallKind.Read);
        McpTools.Find(McpTools.ApplyPlan).Kind.ShouldBe(AgentCallKind.PlanApply);
        McpTools.All.Where(t => t.Kind == AgentCallKind.Direct).Select(t => t.Name).ShouldBe([McpTools.PreparePackageUpload, McpTools.PrepareAppUpload]);
        McpTools.All.Where(t => t.Kind == AgentCallKind.Direct).ShouldAllBe(t => Squid.Core.Services.Messaging.MessageMetadata.RiskOf(t.MessageType) == Squid.Message.Enums.ChangeRisk.Low);
    }

    [Fact]
    public void ThePrepareUploadTool_SendsTheTicketCommand_TakesItsArgumentsAndAnIdempotencyKey()
    {
        var tool = _host.Catalog.Find(McpTools.PreparePackageUpload);
        var schema = Schema(McpTools.PreparePackageUpload);
        var properties = schema["properties"]!.AsObject().Select(p => p.Key).ToList();

        tool.Definition.MessageType.ShouldBe(typeof(Squid.Message.Commands.BuiltInPackages.CreatePackageUploadTicketCommand));
        tool.Operation.HttpMethod.ShouldBe("POST");
        tool.Operation.Template.ShouldBe("api/v2/packages/{packageId}/upload-tickets");
        properties.ShouldContain("packageId");
        properties.ShouldContain("sizeBytes");
        properties.ShouldContain("sha256");
        properties.ShouldContain("version");
        properties.ShouldContain("spaceId");
        schema["required"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldContain("packageId");
        schema["properties"]!["idempotencyKey"]!["pattern"]!.GetValue<string>().ShouldBe(Squid.Core.Services.Idempotency.IdempotencyHeaders.KeyPattern);
        tool.ProtocolTool.Description.ShouldStartWith(Squid.Core.Services.Messaging.MessageMetadata.SummaryOf(typeof(Squid.Message.Commands.BuiltInPackages.CreatePackageUploadTicketCommand)));
        tool.ProtocolTool.Description.ShouldContain("curl");
    }

    [Fact]
    public void ThePrepareAppUploadTool_TakesTheAppAndNoPackage_AndSaysHowToGoOn()
    {
        var tool = _host.Catalog.Find(McpTools.PrepareAppUpload);
        var schema = Schema(McpTools.PrepareAppUpload);
        var properties = schema["properties"]!.AsObject().Select(p => p.Key).ToList();

        tool.Operation.Template.ShouldBe("api/v2/apps/{projectId}/upload-tickets");
        schema["required"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldBe(["projectId"]);
        properties.ShouldNotContain("packageId");
        new[] { "version", "sizeBytes", "sha256", "mode", "spaceId", "idempotencyKey" }.ShouldBeSubsetOf(properties);
        foreach (var said in new[] { "curl", "mode \"page\"", McpTools.WaitUpload, McpTools.PreviewPlan, "App_PublishApp", "A service account's key" }) tool.ProtocolTool.Description.ShouldContain(said);
    }

    // Only a Low change can be a direct tool: a Medium or High one cannot be annotated, so such a row stops the host from starting.
    [Theory]
    [InlineData(typeof(Squid.Message.Commands.BuiltInPackages.CreatePackageUploadTicketCommand), true)]
    [InlineData(typeof(Squid.Message.Commands.BuiltInPackages.PushBuiltInPackageCommand), false)]
    [InlineData(typeof(Squid.Message.Commands.Deployments.Deployment.CreateDeploymentCommand), false)]
    public void ADirectTool_IsAnnotatedOnlyForALowChange(Type command, bool annotated)
    {
        var definition = new McpToolDefinition("squid_change", "Change", "", command);

        if (annotated) McpToolAnnotations.Of(definition).ReadOnlyHint.ShouldBe(false);
        else Should.Throw<InvalidOperationException>(() => McpToolAnnotations.Of(definition));
    }

    // Each curated plan tool previews the command of the stated risk, as a one-operation plan: its arguments are the command's, it sends the preview.
    [Theory]
    [InlineData(McpTools.PlanCreateProject, typeof(Squid.Message.Commands.Deployments.Project.CreateProjectCommand), Squid.Message.Enums.ChangeRisk.Low)]
    [InlineData(McpTools.PlanCreateRelease, typeof(Squid.Message.Commands.Deployments.Release.CreateReleaseCommand), Squid.Message.Enums.ChangeRisk.Medium)]
    [InlineData(McpTools.PlanDeploy, typeof(Squid.Message.Commands.Deployments.Deployment.CreateDeploymentCommand), Squid.Message.Enums.ChangeRisk.High)]
    [InlineData(McpTools.PlanPublish, typeof(Squid.Message.Commands.Publishing.PublishPackageCommand), Squid.Message.Enums.ChangeRisk.High)]
    [InlineData(McpTools.PlanEnrollTarget, typeof(Squid.Message.Commands.Machine.CreateTargetEnrollmentTicketCommand), Squid.Message.Enums.ChangeRisk.High)]
    [InlineData(McpTools.PlanCreateTrigger, typeof(Squid.Message.Commands.ProjectTriggers.CreateProjectTriggerCommand), Squid.Message.Enums.ChangeRisk.High)]
    public void ACuratedPlanTool_PreviewsItsCommand_AsAPlan(string name, Type command, Squid.Message.Enums.ChangeRisk risk)
    {
        var tool = _host.Catalog.Find(name);

        tool.Definition.PlannedType.ShouldBe(command);
        tool.Definition.MessageType.ShouldBe(typeof(Squid.Message.Requests.Plans.CreatePlanRequest));
        tool.Planned.MessageType.ShouldBe(command);
        tool.Planned.Derived.ShouldBeFalse();
        Squid.Core.Services.Messaging.MessageMetadata.RiskOf(command).ShouldBe(risk);
        tool.ProtocolTool.Description.ShouldStartWith(Squid.Core.Services.Messaging.MessageMetadata.SummaryOf(command));
        tool.ProtocolTool.Description.ShouldContain("squid_apply_plan");
    }

    // The annotations each group of tools gets, derived from what it sends (spec table): reads and previews are read-only, the apply is not.
    [Theory]
    [InlineData(McpTools.GetContext, true, false, true, false)]
    [InlineData(McpTools.CallRead, true, false, true, false)]
    [InlineData(McpTools.ListProjects, true, false, true, false)]
    [InlineData(McpTools.PreviewPlan, true, false, true, false)]
    [InlineData(McpTools.PlanDeploy, true, false, true, false)]
    [InlineData(McpTools.ApplyPlan, false, true, true, true)]
    [InlineData(McpTools.PreparePackageUpload, false, false, true, false)]
    [InlineData(McpTools.PrepareAppUpload, false, false, true, false)]
    [InlineData(McpTools.WaitUpload, true, false, true, false)]
    [InlineData(McpTools.WaitUpgrade, true, false, true, false)]
    [InlineData(McpTools.WaitImport, true, false, true, false)]
    [InlineData(McpTools.RecommendRecipes, true, false, true, false)]
    [InlineData(McpTools.PlanPublish, true, false, true, false)]
    public void EachToolGroup_HasItsAnnotations(string name, bool readOnly, bool destructive, bool idempotent, bool openWorld)
    {
        var annotations = _host.Catalog.Find(name).ProtocolTool.Annotations!;

        annotations.ReadOnlyHint.ShouldBe(readOnly);
        annotations.DestructiveHint.ShouldBe(destructive);
        annotations.IdempotentHint.ShouldBe(idempotent);
        annotations.OpenWorldHint.ShouldBe(openWorld);
    }

    [Fact]
    public void ThePlanTools_TakeTheirMessagesArguments()
    {
        var preview = Schema(McpTools.PreviewPlan);
        var project = Schema(McpTools.PlanCreateProject);

        preview["properties"]!["operations"]!["type"]!.GetValue<string>().ShouldBe("array");
        preview["properties"]!["spaceId"].ShouldNotBeNull();
        project["properties"]!["project"].ShouldNotBeNull("the command's own input");
        project["properties"]!["spaceId"]!["type"]!.GetValue<string>().ShouldBe("integer");
        project["properties"]!["operations"].ShouldBeNull("a curated plan tool takes the command, not a plan");
        project.ToJsonString().ShouldNotContain("$ref");
    }

    [Fact]
    public void TheApplyTool_TakesAnIdempotencyKey_AndNeverAConfirmationMethod()
    {
        var apply = Schema(McpTools.ApplyPlan);
        var properties = apply["properties"]!.AsObject().Select(p => p.Key).ToList();

        properties.ShouldContain("token");
        properties.ShouldContain("operations");
        properties.ShouldContain("confirmedPlanId");
        properties.ShouldContain("spaceId");
        properties.ShouldNotContain("confirmationMethod", "only the server says how a plan was confirmed");
        apply["properties"]!["idempotencyKey"]!["pattern"]!.GetValue<string>().ShouldBe(Squid.Core.Services.Idempotency.IdempotencyHeaders.KeyPattern);
        apply["properties"]!["idempotencyKey"]!["maxLength"]!.GetValue<int>().ShouldBe(128);
        (apply["required"]?.AsArray().Select(r => r!.GetValue<string>()) ?? []).ShouldNotContain("confirmationMethod");
    }

    // The publish tools: the recommendation takes the version's route values; the plan takes the command's route values and body; both name the whole flow.
    [Fact]
    public void ThePublishTools_TakeThePackageVersion_AndExplainTheFlow()
    {
        var recommend = Schema(McpTools.RecommendRecipes);
        var publish = Schema(McpTools.PlanPublish);

        recommend["required"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldBe(["packageId", "version"], ignoreOrder: true);
        publish["required"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldContain("packageId");
        publish["required"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldContain("version");
        publish["properties"]!.AsObject().Select(p => p.Key).ShouldContain("environmentId");
        publish["properties"]!.AsObject().Select(p => p.Key).ShouldContain("targetRoles");
        publish["properties"]!.AsObject().Select(p => p.Key).ShouldContain("inputs");
        publish["properties"]!.AsObject().Select(p => p.Key).ShouldContain("spaceId");
        publish["properties"]!["variables"]!["items"]!["properties"]!.AsObject().Select(p => p.Key).ShouldBe(["name", "part", "value", "isSensitive", "generate", "remove"], ignoreOrder: true);
        _host.Catalog.Find(McpTools.PlanPublish).ProtocolTool.Description.ShouldContain("\"$secret\"");

        foreach (var name in new[] { McpTools.RecommendRecipes, McpTools.PlanPublish })
            _host.Catalog.Find(name).ProtocolTool.Description.ShouldContain("squid_prepare_package_upload and its curl, squid_recommend_recipes, squid_plan_publish");
    }

    // A shell-less agent asks for a page ticket (mode, no size or SHA-256), then waits on its public id: the arguments each tool takes say so.
    [Fact]
    public void TheShellLessUploadTools_TakeTheModeAndTheTicketId()
    {
        var prepare = Schema(McpTools.PreparePackageUpload);
        var wait = Schema(McpTools.WaitUpload);
        var tool = _host.Catalog.Find(McpTools.WaitUpload);

        prepare["properties"]!.AsObject().Select(p => p.Key).ShouldContain("mode");
        (prepare["required"]?.AsArray().Select(r => r!.GetValue<string>()) ?? []).ShouldNotContain("sizeBytes");
        (prepare["required"]?.AsArray().Select(r => r!.GetValue<string>()) ?? []).ShouldNotContain("sha256");
        wait["required"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldContain("ticketId");
        tool.Operation.HttpMethod.ShouldBe("GET");
        tool.Operation.Template.ShouldBe("api/v2/package-upload-tickets/{ticketId}/progress");
        _host.Catalog.Find(McpTools.PreparePackageUpload).ProtocolTool.Description.ShouldContain("mode \"page\"");
        _host.Catalog.Find(McpTools.PreparePackageUpload).ProtocolTool.Description.ShouldContain(McpTools.WaitUpload);
        _host.Catalog.Find(McpTools.PreparePackageUpload).ProtocolTool.Description.ShouldContain("sign in as themselves");
        _host.Catalog.Find(McpTools.PreparePackageUpload).ProtocolTool.Description.ShouldContain("A service account's key (no person signs in as it) must pass sizeBytes and sha256");
    }

    [Fact]
    public void TheListReleasesTool_SendsTheReleaseList_FilterableByProjectChannelAndVersion()
    {
        var tool = McpTools.Find(McpTools.ListReleases);
        var properties = Schema(McpTools.ListReleases)["properties"]!.AsObject().Select(p => p.Key).ToList();

        tool.MessageType.ShouldBe(typeof(Squid.Message.Requests.Deployments.Release.ListReleasesRequest));
        tool.Title.ShouldBe("List releases");
        tool.Kind.ShouldBe(AgentCallKind.Read);
        properties.ShouldContain("projectId");
        properties.ShouldContain("version");
        properties.ShouldContain("channelId");
        tool.Usage.ShouldContain("newest first");
        tool.Usage.ShouldContain("never guess an id");
    }

    [Fact]
    public void ThePlanDeployTool_SaysWhereReleaseIdComesFrom_AndToPassTheVersionTheUserNamed()
    {
        var description = _host.Catalog.Find(McpTools.PlanDeploy).ProtocolTool.Description;

        description.ShouldContain($"releaseId comes from {McpTools.ListReleases} or from a release you just created");
        description.ShouldContain("whenever the user names a version, pass it as releaseVersion");
        description.ShouldContain("refuses a releaseId that is another version");
    }

    [Fact]
    public void TheReleaseVersionField_IsAStringInThePlanDeployInputSchema()
    {
        Schema(McpTools.PlanDeploy)["properties"]!["releaseVersion"]!["type"]!.GetValue<string>().ShouldBe("string");
    }

    [Fact]
    public void ThereAre32Tools() => McpTools.All.Count.ShouldBe(32);

    [Fact]
    public void EveryToolsAnnotations_AreDerivedFromTheKindItSends_AllFourSet()
    {
        foreach (var tool in _host.Catalog.Tools)
        {
            var annotations = tool.ProtocolTool.Annotations;
            var reads = tool.Definition.Kind == AgentCallKind.Read;
            var applies = tool.Definition.Kind == AgentCallKind.PlanApply;

            annotations.ShouldNotBeNull(tool.Definition.Name);
            annotations.Title.ShouldBe(tool.Definition.Title);
            annotations.ReadOnlyHint.ShouldBe(reads, tool.Definition.Name);
            annotations.DestructiveHint.ShouldBe(applies, tool.Definition.Name);
            annotations.IdempotentHint.ShouldBe(true, tool.Definition.Name);
            annotations.OpenWorldHint.ShouldBe(applies, tool.Definition.Name);
        }
    }

    [Fact]
    public void ATool_ThatWouldSendADirectChange_CannotBeAnnotated()
    {
        var change = new McpToolDefinition("squid_change", "Change", "", typeof(Squid.Message.Commands.Deployments.Environment.UpdateEnvironmentCommand));

        Should.Throw<InvalidOperationException>(() => McpToolAnnotations.Of(change));
    }

    [Fact]
    public void ACuratedTool_TakesItsOperationsRouteValuesInputAndSpace()
    {
        var log = Schema(McpTools.GetTaskLog);

        log["type"]!.GetValue<string>().ShouldBe("object");
        log["required"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldContain("taskId");
        log["properties"]!["afterSequenceNumber"].ShouldNotBeNull();
        log["properties"]!["take"]!["default"]!.GetValue<int>().ShouldBe(200);
        log["properties"]!["spaceId"].ShouldBeNull("a task is not space-scoped");

        var projects = Schema(McpTools.ListProjects);

        projects["properties"]!["spaceId"]!["type"]!.GetValue<string>().ShouldBe("integer");
        projects["properties"]!["keyword"].ShouldNotBeNull();
        projects.ToJsonString().ShouldNotContain("$ref");
    }

    [Fact]
    public void TheWaitTool_TakesTheTaskTheCursorAndTheWait_AndNamesNoNumberOfLines()
    {
        var wait = Schema(McpTools.WaitTask);

        wait["required"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldContain("taskId");
        wait["properties"]!["afterSequenceNumber"].ShouldNotBeNull();
        wait["properties"]!["waitSeconds"].ShouldNotBeNull();
        wait["properties"]!["take"]!["default"].ShouldBeNull("a wait for the end answers fewer lines than a wait for the next one");
        wait["properties"]!["spaceId"].ShouldBeNull("a task is not space-scoped");
        _host.Catalog.Find(McpTools.WaitTask).ProtocolTool.Description.ShouldContain("untrusted");
    }

    [Fact]
    public void TheSearchTool_DefaultsToTheSearchLimit()
    {
        var host = new McpTestHost(new McpSetting { SearchLimit = 7 });

        JsonNodeOf(host, McpTools.SearchOperations)["properties"]!["take"]!["default"]!.GetValue<int>().ShouldBe(7);
    }

    [Fact]
    public void TheStepTypeListTool_DefaultsToTheStepTypeLimit()
    {
        var host = new McpTestHost(new McpSetting { StepTypeLimit = 9 });

        JsonNodeOf(host, McpTools.ListStepTypes)["properties"]!["take"]!["default"]!.GetValue<int>().ShouldBe(9);
    }

    [Fact]
    public void CallRead_HasTheFixedNamedOperationShape()
    {
        var schema = Schema(McpTools.CallRead);

        schema["properties"]!.AsObject().Select(p => p.Key).ShouldBe(["operationId", "routeValues", "query", "spaceId"]);
        schema["required"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldBe(["operationId"]);
    }

    [Fact]
    public void EveryToolDescription_StartsWithItsMessagesSummary()
    {
        _host.Catalog.Find(McpTools.ListProjects).ProtocolTool.Description.ShouldStartWith("List the projects of the current space.");
        _host.Catalog.Find(McpTools.GetTaskLog).ProtocolTool.Description.ShouldContain("untrusted");
    }

    [Fact]
    public void ARow_ThatNoCanonicalOperationBinds_DoesNotResolve()
    {
        var host = new McpTestHost(definitions: [Unbound]);

        Should.Throw<InvalidOperationException>(() => host.Catalog.Tools).Message.ShouldContain("GetProjectRequest");
    }

    // The tools resolve while the endpoint is mapped, at startup: a broken row stops the host instead of failing every call.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MappingTheEndpoint_ResolvesEveryTool(bool broken)
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();

        builder.Services.AddRouting();
        builder.Services.AddSquidMcp();
        builder.Services.AddSingleton((broken ? new McpTestHost(definitions: [Unbound]) : _host).Catalog);

        using var app = builder.Build();

        if (broken) Should.Throw<InvalidOperationException>(() => app.MapSquidMcp());
        else Should.NotThrow(() => app.MapSquidMcp());
    }

    // A message's see-also hint names MCP tools by name: each one it names is a tool of the table, so a renamed tool cannot leave a dead hint.
    [Fact]
    public void EveryToolASeeAlsoHintNames_IsInTheTable()
    {
        var messages = typeof(Squid.Message.Attributes.SeeAlsoAttribute).Assembly.GetTypes().Where(t => t.GetCustomAttributes(typeof(Squid.Message.Attributes.SeeAlsoAttribute), false).Length > 0).ToList();
        var named = messages.SelectMany(t => Regex.Matches(Squid.Core.Services.Messaging.MessageMetadata.SeeAlsoOf(t), "squid_[a-z_]+").Select(m => m.Value)).Distinct().ToList();

        messages.ShouldNotBeEmpty();
        named.ShouldBe([McpTools.ListStepTypes, McpTools.DescribeStepType, McpTools.DescribeResourceType, McpTools.ListProjectTriggerTypes, McpTools.DescribeProjectTriggerType], ignoreOrder: true);
        named.ShouldAllBe(n => McpTools.Find(n) != null);
    }

    // The step-type tools take the catalog's filters and type, and each explains the whole flow: list, describe, fill required keys, preview.
    [Fact]
    public void TheStepTypeTools_TakeTheirFilters_AndExplainTheFlow()
    {
        var list = Schema(McpTools.ListStepTypes);
        var describe = Schema(McpTools.DescribeStepType);

        list["properties"]!.AsObject().Select(p => p.Key).ShouldBe(["category", "targetKind", "skip", "take"], ignoreOrder: true, "the filters plus the paging every canonical list takes");
        list["properties"]!["spaceId"].ShouldBeNull("the catalog is server-level");
        describe["required"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldBe(["type"]);

        foreach (var name in new[] { McpTools.ListStepTypes, McpTools.DescribeStepType })
        {
            var description = _host.Catalog.Find(name).ProtocolTool.Description;

            description.ShouldContain(McpTools.ListStepTypes);
            description.ShouldContain(McpTools.DescribeStepType);
            description.ShouldContain("requiredWhen");
            description.ShouldContain("commonProperties");
            description.ShouldContain(McpTools.PreviewPlan);
            _host.Catalog.Find(name).Definition.Kind.ShouldBe(AgentCallKind.Read);
        }
    }

    [Fact]
    public void TheProjectTriggerTypeTools_TakeTheirArguments_AndExplainTheFlow()
    {
        var list = Schema(McpTools.ListProjectTriggerTypes);
        var describe = Schema(McpTools.DescribeProjectTriggerType);

        list["properties"]!.AsObject().Select(p => p.Key).ShouldBe(["triggerType", "skip", "take"], ignoreOrder: true);
        list["properties"]!["spaceId"].ShouldBeNull("the catalog is server-level");
        describe["required"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldBe(["triggerType", "actionType"], ignoreOrder: true);
        describe["properties"]!["spaceId"].ShouldBeNull("the catalog is server-level");

        foreach (var name in new[] { McpTools.ListProjectTriggerTypes, McpTools.DescribeProjectTriggerType })
        {
            var description = _host.Catalog.Find(name).ProtocolTool.Description;

            description.ShouldContain(McpTools.ListProjectTriggerTypes);
            description.ShouldContain(McpTools.DescribeProjectTriggerType);
            description.ShouldContain(McpTools.PreviewPlan);
            _host.Catalog.Find(name).Definition.Kind.ShouldBe(AgentCallKind.Read);
        }
    }

    private static readonly McpToolDefinition Unbound = McpToolDefinition.Sends<Squid.Message.Requests.Deployments.Project.GetProjectRequest>("squid_unbound", "Unbound", "");

    private System.Text.Json.Nodes.JsonNode Schema(string tool) => JsonNodeOf(_host, tool);

    private static System.Text.Json.Nodes.JsonNode JsonNodeOf(McpTestHost host, string tool) => System.Text.Json.Nodes.JsonNode.Parse(host.Catalog.Find(tool).ProtocolTool.InputSchema.GetRawText())!;
}
