using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Squid.Api.Mcp;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Settings.Mcp;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.AiAgents;
using Squid.Message.Requests.Deployments.ActionTypes;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.UnitTests.Mcp;

/// <summary>
/// The invoker's pipeline: every tool sends exactly one message through the Mediator, declared submitted (a read with no credentials, the apply of
/// a plan with an idempotency key) before it is sent and cleared after, bound by the canonical binding rule from the tool's arguments; squid_call_read refuses a change; failures and successes
/// come back as tool results.
/// </summary>
public class McpToolInvokerTests
{
    private readonly McpTestHost _host = new();

    public static IEnumerable<object[]> EveryTool() => McpTools.All.Select(t => new object[] { t.Name });

    // The wiring guard: a tool that skipped Submit, bypassed the Mediator, or sent the wrong message turns this red.
    [Theory]
    [MemberData(nameof(EveryTool))]
    public async Task EveryTool_SendsOneMessage_ThroughTheMediator_SubmittedFirst(string name)
    {
        var declaredWhenSent = false;

        _host.Mediator.OnSend = m => declaredWhenSent = _host.CallContext.Declared.Contains(m);

        var result = await _host.CallAsync(name, SampleArguments(name));

        result.IsError.ShouldBe(false, Text(result));
        _host.Mediator.Sent.Count.ShouldBe(1);
        _host.CallContext.Submitted.ShouldBe(_host.Mediator.Sent);
        declaredWhenSent.ShouldBeTrue("the message must be declared submitted before it enters the pipe");
        _host.CallContext.Declared.ShouldBeEmpty("the declaration is cleared once the call is done");
        _host.Mediator.Sent[0].GetType().ShouldBe(_host.Catalog.Find(name).Definition.MessageType ?? typeof(ListEnvironmentsRequest));
    }

    // A direct (Low) change always carries an idempotency key, so the gate lets an AI agent send it and a retry replays the first answer.
    [Fact]
    public async Task ThePrepareUploadTool_SendsTheTicketCommand_WithAKeyDerivedFromItsArguments()
    {
        await _host.CallAsync(McpTools.PreparePackageUpload, UploadArguments());
        await _host.CallAsync(McpTools.PreparePackageUpload, UploadArguments());
        await _host.CallAsync(McpTools.PreparePackageUpload, UploadArguments(sizeBytes: 43));

        var sent = _host.Mediator.Sent.Cast<Squid.Message.Commands.BuiltInPackages.CreatePackageUploadTicketCommand>().ToList();
        var keys = sent.Select(m => _host.CallContext.DeclaredCredentials[m].IdempotencyKey).ToList();

        sent[0].PackageId.ShouldBe("Acme.Web");
        sent[0].SizeBytes.ShouldBe(42);
        sent[0].SpaceId.ShouldBe(3);
        keys[0].ShouldStartWith(Squid.Core.Services.Plans.McpIdempotencyKeys.Prefix);
        keys[0].ShouldMatch(Squid.Core.Services.Idempotency.IdempotencyHeaders.KeyPattern);
        keys[1].ShouldBe(keys[0], "the same arguments are the same key: a retry replays");
        keys[2].ShouldNotBe(keys[0], "other arguments are another key");
    }

    // A replay never hands back a dead upload URL: within one lifetime-long slot the key is the same, in the next one it is new.
    [Fact]
    public void ADerivedKey_ForAShortLivedAnswer_ChangesWithTheSlotOfItsLifetime()
    {
        var lifetime = TimeSpan.FromMinutes(10);
        var slotStart = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        string Key(DateTimeOffset now, TimeSpan? life = null) => Squid.Core.Services.Plans.McpIdempotencyKeys.ForCall("squid_prepare_package_upload", "{\"a\":1}", now, life ?? lifetime);

        Key(slotStart).ShouldBe(Key(slotStart.AddMinutes(9).AddSeconds(59)));
        Key(slotStart.AddMinutes(10)).ShouldNotBe(Key(slotStart));
        Key(slotStart.AddDays(1), TimeSpan.Zero).ShouldBe(Key(slotStart, TimeSpan.Zero), "an answer without a lifetime keys by the arguments alone");
        _host.Catalog.Find(McpTools.PreparePackageUpload).Definition.AnswerLifetime.ShouldBe(Squid.Core.Services.Packages.BuiltIn.Uploads.PackageUploadTicketCodec.Lifetime);
    }

    [Fact]
    public async Task ThePrepareUploadTool_UsesTheCallsOwnIdempotencyKey_WhenItNamesOne()
    {
        await _host.CallAsync(McpTools.PreparePackageUpload, UploadArguments(idempotencyKey: "fresh-1"));

        _host.CallContext.DeclaredCredentials[_host.Mediator.Sent.Single()].IdempotencyKey.ShouldBe("fresh-1");
    }

    // A harness without a shell hands the person the page; either way the next tool is the recipe recommendation.
    [Theory]
    [InlineData("https://squid.example/uploads/squ1.a.b", "ask the user to open https://squid.example/uploads/squ1.a.b and choose the file")]
    [InlineData("/uploads/squ1.a.b", "ask the user to open Squid in their browser at /uploads/squ1.a.b (Squid cannot give a full link: ServerUrl:ExternalUrl is not set")]
    public async Task ThePrepareUploadTool_SaysToRunTheCurl_OrToSendThePersonToThePage_ThenToRecommendRecipes(string pageUrl, string expectedPage)
    {
        _host.Mediator.Answer = _ => new Squid.Message.Commands.BuiltInPackages.PackageUploadTicketDto { UploadUrl = "https://squid.example/api/v2/package-uploads/squ1.a.b", PageUrl = pageUrl, Curl = "curl", ExpiresAt = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero) };

        var result = await _host.CallAsync(McpTools.PreparePackageUpload, UploadArguments());
        var nextStep = Structured(result)[McpToolResults.NextStepProperty]!.GetValue<string>();

        result.IsError.ShouldBe(false, Text(result));
        Structured(result)["data"]!["pageUrl"]!.GetValue<string>().ShouldBe(pageUrl);
        nextStep.ShouldStartWith("If you can run a shell, run the curl with <file> replaced by the file's path, before 2026-12-06 10:00:00 UTC; otherwise ");
        nextStep.ShouldContain(expectedPage);
        nextStep.ShouldEndWith("Then call squid_recommend_recipes with the package id and version.");
        Text(result).ShouldContain($"Next step: {nextStep}");
    }

    [Fact]
    public async Task AReadTool_StillCarriesNoKey()
    {
        await _host.CallAsync(McpTools.ListProjects, new { });

        _host.CallContext.DeclaredCredentials[_host.Mediator.Sent.Single()].ShouldBeNull();
    }

    [Fact]
    public async Task ACuratedTool_BindsRouteValuesInputAndDefaults()
    {
        await _host.CallAsync(McpTools.GetTaskLog, new { taskId = 42, afterSequenceNumber = 7 });

        var sent = (GetServerTaskLogsRequest)_host.Mediator.Sent.Single();

        sent.TaskId.ShouldBe(42);
        sent.AfterSequenceNumber.ShouldBe(7);
        sent.Take.ShouldBe(McpSetting.DefaultLogTailLines);
    }

    [Fact]
    public async Task AnArgumentGiven_WinsOverTheDefault()
    {
        await _host.CallAsync(McpTools.GetTaskLog, new { taskId = 42, take = 5 });

        ((GetServerTaskLogsRequest)_host.Mediator.Sent.Single()).Take.ShouldBe(5);
    }

    [Fact]
    public async Task TheSpaceIdArgument_IsTheMessagesSpaceId()
    {
        await _host.CallAsync(McpTools.ListProjects, new { spaceId = 3, keyword = "web" });

        var sent = (ListProjectsRequest)_host.Mediator.Sent.Single();

        sent.SpaceId.ShouldBe(3);
        sent.Keyword.ShouldBe("web");
    }

    [Fact]
    public async Task WithoutASpaceIdArgument_TheMessageKeepsNone_ForTheHeaderToFill()
    {
        await _host.CallAsync(McpTools.ListProjects);

        ((ListProjectsRequest)_host.Mediator.Sent.Single()).SpaceId.ShouldBeNull();
    }

    [Fact]
    public async Task CallRead_SendsTheNamedRead_WithItsRouteValuesAndQuery()
    {
        await _host.CallAsync(McpTools.CallRead, new { operationId = "ServerTask_GetTaskLogs", routeValues = new { taskId = 9 }, query = new { take = 3 }, spaceId = 2 });

        var sent = (GetServerTaskLogsRequest)_host.Mediator.Sent.Single();

        sent.TaskId.ShouldBe(9);
        sent.Take.ShouldBe(3);
    }

    [Fact]
    public async Task CallRead_RefusesAChange_AndSendsNothing()
    {
        var result = await _host.CallAsync(McpTools.CallRead, new { operationId = "Environment_UpdateEnvironment", routeValues = new { id = 1 }, query = new { name = "x" } });

        result.IsError.ShouldBe(true);
        Structured(result)["errorKind"]!.GetValue<string>().ShouldBe("OperationChangesState");
        Structured(result)["code"]!.GetValue<int>().ShouldBe(400);
        _host.Mediator.Sent.ShouldBeEmpty();
        _host.CallContext.Submitted.ShouldBeEmpty();
    }

    [Fact]
    public async Task CallRead_OnAnUnknownOperation_IsAToolError_ThatPointsToSearch()
    {
        var result = await _host.CallAsync(McpTools.CallRead, new { operationId = "Nope_Nothing" });

        result.IsError.ShouldBe(true);
        Structured(result)["errorKind"]!.GetValue<string>().ShouldBe("UnknownOperation");
        Structured(result)["nextStep"]!.GetValue<string>().ShouldContain("squid_search_operations");
        _host.Mediator.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task CallRead_WithoutAnOperationId_IsAProtocolError()
    {
        var error = await Should.ThrowAsync<McpProtocolException>(() => _host.CallAsync(McpTools.CallRead, new { query = new { } }));

        error.ErrorCode.ShouldBe(McpErrorCode.InvalidParams);
    }

    [Fact]
    public async Task ASpaceIdThatIsNoNumber_IsAProtocolError()
    {
        await Should.ThrowAsync<McpProtocolException>(() => _host.CallAsync(McpTools.ListProjects, new { spaceId = "default" }));
    }

    [Fact]
    public async Task AMissingRouteValue_IsAToolError_ThatSaysFixTheArguments()
    {
        var result = await _host.CallAsync(McpTools.GetTask);

        result.IsError.ShouldBe(true);
        Structured(result)["errorKind"]!.GetValue<string>().ShouldBe("MissingRouteValue");
        _host.Mediator.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailureInThePipe_IsAToolError_WithTheRestEnvelopeAndNextStep()
    {
        _host.Mediator.Throw = new AiAgentAccessDisabledException(1);

        var result = await _host.CallAsync(McpTools.ListEnvironments);
        var structured = Structured(result);

        result.IsError.ShouldBe(true);
        structured["code"]!.GetValue<int>().ShouldBe(403);
        structured["errorKind"]!.GetValue<string>().ShouldBe("AiAgentAccessDisabled");
        structured["nextStep"]!.GetValue<string>().ShouldContain("disabled");
        Text(result).ShouldContain("Next step:");
        _host.CallContext.Declared.ShouldBeEmpty("a failed call clears its declaration too");
    }

    [Fact]
    public async Task EnumArguments_MayBeNamesOrNumbers()
    {
        await _host.CallAsync(McpTools.CallRead, new { operationId = "Agent_SearchOperations", query = new { kind = "read", take = 2 } });

        ((Squid.Message.Requests.AiAgents.SearchOperationsRequest)_host.Mediator.Sent.Single()).Take.ShouldBe(2);
    }

    [Fact]
    public async Task ResultEnums_AreNames()
    {
        _host.Mediator.Answer = _ => new AgentContextDto { Spaces = [new AgentSpaceDto { Id = 1, Policy = new SpaceAgentPolicyDto { AgentAccess = AgentAccess.ReadOnly } }] };

        var result = await _host.CallAsync(McpTools.GetContext);

        Structured(result)["data"]!["spaces"]![0]!["policy"]!["agentAccess"]!.GetValue<string>().ShouldBe("ReadOnly");
        Text(result).ShouldContain("\"agentAccess\":\"ReadOnly\"");
    }

    [Fact]
    public async Task TheStepTypeTools_BindTheirArguments_AndAnswerEnumsAsNames()
    {
        await _host.CallAsync(McpTools.ListStepTypes, new { category = "Kubernetes", targetKind = "KubernetesAgent" });
        await _host.CallAsync(McpTools.DescribeStepType, new { type = "Squid.Script" });

        var list = (ListActionTypesRequest)_host.Mediator.Sent[0];

        list.Category.ShouldBe(ActionTypeCategory.Kubernetes);
        list.TargetKind.ShouldBe(ActionTargetKind.KubernetesAgent);
        list.Take.ShouldBe(McpSetting.DefaultStepTypeLimit, "an agent sees the whole catalog without paging");
        ((GetActionTypeRequest)_host.Mediator.Sent[1]).Type.ShouldBe("Squid.Script");

        _host.Mediator.Answer = _ => RunScriptActionTypeDescriptor.Definition;

        var described = Structured(await _host.CallAsync(McpTools.DescribeStepType, new { type = "Squid.Script" }))["data"]!;

        described["runsOn"]!.GetValue<string>().ShouldBe("Target");
        var properties = described["properties"]!.AsArray();
        var body = properties.Single(p => p!["key"]!.GetValue<string>() == SpecialVariables.Action.ScriptBody)!;
        var source = properties.Single(p => p!["key"]!.GetValue<string>() == SpecialVariables.Action.ScriptSource)!;
        body["required"]!.GetValue<string>().ShouldBe("When");
        body["requiredWhen"]!.GetValue<string>().ShouldBe($"{SpecialVariables.Action.ScriptSource}={SpecialVariables.ScriptSources.Inline}");
        source.AsObject().ContainsKey("required").ShouldBeFalse("a default requirement is not written");
    }

    [Fact]
    public async Task TheProjectTriggerTypeTools_BindTheirArguments_AndAnswerEnumsAsNames()
    {
        await _host.CallAsync(McpTools.ListProjectTriggerTypes, new { triggerType = "Scheduled" });
        await _host.CallAsync(McpTools.DescribeProjectTriggerType, new { triggerType = "Scheduled", actionType = "DeployNewRelease" });

        var list = (ListProjectTriggerTypesRequest)_host.Mediator.Sent[0];
        var describe = (GetProjectTriggerTypeRequest)_host.Mediator.Sent[1];

        list.TriggerType.ShouldBe("Scheduled");
        describe.TriggerType.ShouldBe("Scheduled");
        describe.ActionType.ShouldBe("DeployNewRelease");

        _host.Mediator.Answer = _ => new Squid.Message.Models.ProjectTriggers.ProjectTriggerTypeSpec
        {
            TriggerType = "Scheduled",
            ActionType = "DeployNewRelease",
            DisplayName = "Scheduled: Deploy New Release",
            Fields = [new Squid.Message.Models.ProjectTriggers.ProjectTriggerConfigFieldSpec { Path = "schemaVersion", Type = "integer", Required = Squid.Message.Models.ProjectTriggers.ProjectTriggerFieldRequirement.Always }]
        };

        var described = Structured(await _host.CallAsync(McpTools.DescribeProjectTriggerType, new { triggerType = "Scheduled", actionType = "DeployNewRelease" }))["data"]!;

        described["fields"]![0]!["required"]!.GetValue<string>().ShouldBe("Always");
    }

    // How many lines it carries when the call does not say depends on what it waits for (200, or the last 30 of a wait for the end), so the tool fills in none.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheWaitTool_BindsTheCursorAndWait_AndLeavesTheNumberOfLinesToTheWait(bool untilDone)
    {
        await _host.CallAsync(McpTools.WaitTask, new { taskId = 42, afterSequenceNumber = 7, waitSeconds = 5, untilDone });

        var sent = (WaitServerTaskProgressRequest)_host.Mediator.Sent.Single();

        (sent.TaskId, sent.AfterSequenceNumber, sent.WaitSeconds, sent.UntilDone, sent.Take).ShouldBe((42, 7L, 5, untilDone, null));
    }

    [Fact]
    public async Task TheWaitTool_WithoutAWait_WaitsTheDefault()
    {
        await _host.CallAsync(McpTools.WaitTask, new { taskId = 42 });

        ((WaitServerTaskProgressRequest)_host.Mediator.Sent.Single()).WaitSeconds.ShouldBe(WaitServerTaskProgressRequest.DefaultWaitSeconds);
    }

    // A wait (or a task read) says how to go on: call again with the next cursor while it runs, report how it ended once it finished.
    [Theory]
    [InlineData(false, false, false, "squid_wait_task again with afterSequenceNumber 12")]
    [InlineData(false, false, true, "squid_list_interruptions (taskId 42)")]
    [InlineData(true, false, false, "The task finished: Success")]
    [InlineData(true, true, false, "More lines follow")]
    public async Task AWaitResult_SaysWhatToDoNext(bool completed, bool moreLines, bool pendingInterruptions, string nextStep)
    {
        _host.Mediator.Answer = _ => new Squid.Message.Models.Deployments.ServerTask.ServerTaskProgressUpdateDto { TaskId = 42, State = completed ? "Success" : "Executing", IsCompleted = completed, HasMoreLines = moreLines, HasPendingInterruptions = pendingInterruptions, NextSequenceNumber = 12 };

        var result = await _host.CallAsync(McpTools.WaitTask, new { taskId = 42 });

        result.IsError.ShouldBe(false);
        Structured(result)["nextStep"]!.GetValue<string>().ShouldContain(nextStep);
        Structured(result)["data"]!["state"]!.GetValue<string>().ShouldBe(completed ? "Success" : "Executing");
        Text(result).ShouldContain("Next step:");
    }

    // The interruptions of a task are a person's to answer: the agent tells the user what they ask and follows the task, never answers them.
    [Theory]
    [InlineData(0, null, "Nothing waits for a person now")]
    [InlineData(1, null, "Only a person answers these, in Squid")]
    [InlineData(1, "Ops", "a member of its responsible teams")]
    public async Task AnInterruptionsRead_SaysOnlyAPersonAnswers(int count, string team, string nextStep)
    {
        var items = Enumerable.Range(1, count).Select(i => new Squid.Message.Models.Deployments.Interruption.InterruptionDto { Id = i, Instructions = "check", Options = ["Proceed", "Abort"], ResponsibleTeams = team == null ? [] : [new Squid.Message.Models.Deployments.Interruption.InterruptionTeamDto { Id = 3, Name = team }] }).ToList();

        _host.Mediator.Answer = _ => new Squid.Message.Response.PagedResult<Squid.Message.Models.Deployments.Interruption.InterruptionDto> { Items = items, TotalCount = count };

        var result = await _host.CallAsync(McpTools.ListInterruptions, new { taskId = 42, spaceId = 1 });

        result.IsError.ShouldBe(false, Text(result));
        Structured(result)["nextStep"]!.GetValue<string>().ShouldContain(nextStep);
    }

    // A paused task (no interruption) waits for a person to resume it: the agent tells the user and waits less often, not in a tight loop.
    [Fact]
    public async Task APausedTask_SaysItWaitsForAPerson_AndToWaitLessOften()
    {
        _host.Mediator.Answer = _ => new Squid.Message.Models.Deployments.ServerTask.ServerTaskProgressUpdateDto { TaskId = 42, State = "Paused", NextSequenceNumber = 3 };

        var nextStep = Structured(await _host.CallAsync(McpTools.WaitTask, new { taskId = 42 }))["nextStep"]!.GetValue<string>();

        nextStep.ShouldContain("paused");
        nextStep.ShouldContain("waitSeconds 25");
        nextStep.ShouldContain("afterSequenceNumber 3");
    }

    [Theory]
    [InlineData("Executing", false, "follow it with squid_wait_task (taskId 42)")]
    [InlineData("Failed", true, "The task finished: Failed")]
    public async Task ATaskRead_PointsAtTheWaitTool_WhileItRuns(string state, bool completed, string nextStep)
    {
        _host.Mediator.Answer = _ => new Squid.Message.Models.Deployments.ServerTask.ServerTaskSummaryDto { Id = 42, State = state, IsCompleted = completed };

        Structured(await _host.CallAsync(McpTools.GetTask, new { taskId = 42 }))["nextStep"]!.GetValue<string>().ShouldContain(nextStep);
    }

    [Fact]
    public async Task OtherReads_CarryNoNextStep()
    {
        Structured(await _host.CallAsync(McpTools.ListEnvironments))["nextStep"].ShouldBeNull();
    }

    [Fact]
    public async Task AReadWithoutData_IsNotFound()
    {
        _host.Mediator.WithoutData = true;

        var result = await _host.CallAsync(McpTools.DescribeOperation, new { operationId = "Nope" });

        result.IsError.ShouldBe(true);
        Structured(result)["code"]!.GetValue<int>().ShouldBe(404);
    }

    [Fact]
    public async Task ALongResult_IsCut_AtMaxResultChars_AndMarkedTruncated()
    {
        var host = new McpTestHost(new McpSetting { MaxResultChars = 50 });

        host.Mediator.Answer = _ => new AgentContextDto { ServerUrl = new string('x', 500) };

        var result = await host.CallAsync(McpTools.GetContext);

        result.IsError.ShouldBe(false);
        ((TextContentBlock)result.Content[0]).Text.Length.ShouldBe(50);
        Structured(result)["truncated"]!.GetValue<bool>().ShouldBeTrue();
        Structured(result)["totalChars"]!.GetValue<int>().ShouldBeGreaterThan(500);
    }

    [Fact]
    public async Task CrossSpaceRefusal_IsForbiddenAsOnCanonicalRest()
    {
        _host.Mediator.Throw = new CrossSpaceAccessDeniedException(7, 3);

        var result = await _host.CallAsync(McpTools.ListEnvironments, new { spaceId = 3 });

        result.IsError.ShouldBe(true);
        Structured(result)["code"]!.GetValue<int>().ShouldBe(403);
    }

    // REST writes the status as its number; so does MCP. Every other enum, errorKind included, is a name.
    [Fact]
    public async Task AnErrorsCode_IsTheStatusNumber_AsOnRest()
    {
        _host.Mediator.Throw = new AiAgentAccessDisabledException(1);

        var structured = Structured(await _host.CallAsync(McpTools.ListEnvironments));

        structured["code"]!.GetValueKind().ShouldBe(JsonValueKind.Number);
        structured["code"]!.GetValue<int>().ShouldBe(403);
        structured["errorKind"]!.GetValue<string>().ShouldBe("AiAgentAccessDisabled");
    }

    [Theory]
    [InlineData("ab\U0001F600cd", 3, 2)]   // the cut would keep the pair's first half: it moves back before the pair
    [InlineData("ab\U0001F600cd", 4, 4)]   // after the whole pair
    [InlineData("abcdef", 3, 3)]
    public void ACut_NeverSplitsASurrogatePair(string text, int max, int expected)
    {
        McpToolResults.CutAt(text, max).ShouldBe(expected);
    }

    [Fact]
    public async Task AWholeResult_IsDataAsStructuredContentAndText()
    {
        var result = await _host.CallAsync(McpTools.ListEnvironments);

        Structured(result)["truncated"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode.DeepEquals(Structured(result)["data"], JsonNode.Parse(Text(result))).ShouldBeTrue();
    }

    public static object SampleArguments(string tool) => tool switch
    {
        McpTools.DescribeOperation => new { operationId = "Environment_ListEnvironments" },
        McpTools.CallRead => new { operationId = "Environment_ListEnvironments" },
        McpTools.GetTask or McpTools.GetTaskLog or McpTools.WaitTask or McpTools.ListInterruptions => new { taskId = 1 },
        McpTools.WaitUpgrade => new { machineId = 1 },
        McpTools.WaitImport => new { sessionId = "0f8fad5b-d9cb-469f-a165-70867728950e" },
        McpTools.DescribeStepType => new { type = "Squid.Script" },
        McpTools.DescribeResourceType => new { kind = "accounts" },
        McpTools.PreviewPlan => new { operations = new[] { new { operationId = "Environment_UpdateEnvironment", routeValues = new { id = 1 }, body = new { name = "x" } } } },
        McpTools.ApplyPlan => new { token = "sqp1.token", operations = new[] { new { operationId = "Environment_UpdateEnvironment", routeValues = new { id = 1 }, body = new { name = "x" } } } },
        McpTools.PlanCreateProject => new { project = new { name = "web", slug = "web", lifecycleId = 3, projectGroupId = 4 } },
        McpTools.PlanCreateRelease => new { projectId = 5, channelId = 6, version = "1.0.0" },
        McpTools.PlanDeploy => new { releaseId = 7, environmentId = 8 },
        McpTools.PreparePackageUpload => UploadArguments(),
        McpTools.PrepareAppUpload => new { projectId = 5, version = "1.2.3", sizeBytes = 42, sha256 = new string('a', 64) },
        McpTools.WaitUpload => new { ticketId = "0123456789abcdef0123456789abcdef" },
        McpTools.RecommendRecipes => new { packageId = "Acme.Web", version = "1.2.3", spaceId = 3 },
        McpTools.PlanPublish => new { packageId = "Acme.Web", version = "1.2.3", environmentId = 8, targetRoles = new[] { "web" }, inputs = new { hostPort = "8080" }, spaceId = 3 },
        McpTools.ListTriggers => new { projectId = 5 },
        McpTools.PlanCreateTrigger => new { projectId = 5, name = "Watch Git", triggerType = "GitRepository", actionType = "CreateRelease", configuration = new { schemaVersion = 1, channelId = 6, repositories = new[] { new { url = "https://example.com/team/app.git", branch = "main", includePaths = new[] { "src/**" }, excludePaths = new[] { "src/generated/**" } } } } },
        McpTools.DescribeProjectTriggerType => new { triggerType = "Scheduled", actionType = "DeployNewRelease" },
        _ => null
    };

    private static object UploadArguments(string idempotencyKey = null, long sizeBytes = 42) => new { packageId = "Acme.Web", version = "1.2.3", sizeBytes, sha256 = new string('a', 64), spaceId = 3, idempotencyKey };

    private static JsonNode Structured(CallToolResult result) => JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
}
