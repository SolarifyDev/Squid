using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Autofac;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Squid.Api.Controllers;
using Squid.Api.Plans;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents.Contract;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Jobs;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Xunit;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Routing;

public sealed class RunbookApiE2EFixture : ApiHostE2EFixture<RunbookApiE2ETests>
{
    protected override void ConfigureHostContainer(ContainerBuilder builder)
    {
        builder.RegisterType<AcceptingBackgroundJobClient>()
            .As<ISquidBackgroundJobClient>()
            .InstancePerLifetimeScope();
    }

    private sealed class AcceptingBackgroundJobClient : NoOpBackgroundJobClient, ISquidBackgroundJobClient
    {
        public new string Enqueue<T>(Expression<Func<T, Task>> methodCall, string queue = "default") =>
            Guid.NewGuid().ToString("N");
    }
}

[Trait("Category", "E2E")]
public class RunbookApiE2ETests(RunbookApiE2EFixture fixture)
    : IClassFixture<RunbookApiE2EFixture>
{
    private const string BasePath = "/api/v2/runbooks";

    [Fact]
    public async Task Create_AcceptsSpaceHeaderAndKeepsOwnedVariableSetOutOfGenericApi()
    {
        var owner = await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, [], 1);
        var project = await PinnedProject.CreateAsync(fixture, owner.Jwt, $"runbook-{Guid.NewGuid():N}");

        var create = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, BasePath,
            new { runbook = new { projectId = project.ProjectId, name = "HTTP Runbook" } });
        create.Code.ShouldBe(200, create.Raw);
        create.Data!["spaceId"]!.GetValue<int>().ShouldBe(1);
        var variableSetId = create.Data!["variableSetId"]!.GetValue<int>();

        var list = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get, "/api/v2/variable-sets");
        list.Status.ShouldBe(HttpStatusCode.OK, list.Raw);
        var visibleIds = ((JsonArray)list.Data!["items"]!).Select(set => set!["id"]!.GetValue<int>()).ToArray();
        visibleIds.ShouldContain(project.VariableSetId);
        visibleIds.ShouldNotContain(variableSetId);

        var detail = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/variable-sets/{variableSetId}");
        detail.Status.ShouldBe(HttpStatusCode.NotFound, detail.Raw);
        var delete = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Delete, $"/api/v2/variable-sets/{variableSetId}");
        delete.Status.ShouldBe(HttpStatusCode.NotFound, delete.Raw);

        var reserved = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/variable-sets",
            new { name = "Reserved owner type", ownerType = VariableSetOwnerType.Runbook });
        reserved.Status.ShouldBe(HttpStatusCode.BadRequest, reserved.Raw);
    }

    [Fact]
    public async Task CanonicalRoutes_UseRouteIdentityAndPagedListEnvelope()
    {
        var owner = await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, [], 1);
        var project = await PinnedProject.CreateAsync(fixture, owner.Jwt, $"runbook-v2-{Guid.NewGuid():N}");
        var projectId = project.ProjectId;

        var created = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, BasePath,
            new { runbook = new { projectId, name = "Canonical Runbook" } });
        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);
        var id = created.Data!["id"]!.GetValue<int>();

        var updated = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Put, $"{BasePath}/{id}",
            new { id = int.MaxValue, projectId, runbook = new { name = "Updated Runbook" } });
        updated.Status.ShouldBe(HttpStatusCode.OK, updated.Raw);
        updated.Data!["id"]!.GetValue<int>().ShouldBe(id);
        updated.Data!["name"]!.GetValue<string>().ShouldBe("Updated Runbook");

        var copied = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, $"{BasePath}/{id}/copies",
            new { sourceRunbookId = int.MaxValue, projectId, name = "Copied Runbook" });
        copied.Status.ShouldBe(HttpStatusCode.OK, copied.Raw);
        var copyId = copied.Data!["id"]!.GetValue<int>();
        copyId.ShouldNotBe(id);

        var list = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get, $"{BasePath}?projectId={projectId}&pageSize=1");
        list.Status.ShouldBe(HttpStatusCode.OK, list.Raw);
        list.Data!["totalCount"]!.GetValue<int>().ShouldBe(2);
        ((JsonArray)list.Data!["items"]!).ShouldHaveSingleItem();

        var deleted = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Delete,
            $"{BasePath}/{copyId}?projectId={projectId}&id={id}");
        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        deleted.Data!["id"]!.GetValue<int>().ShouldBe(copyId);

        var missing = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get, $"{BasePath}/{copyId}?projectId={projectId}");
        missing.Status.ShouldBe(HttpStatusCode.NotFound, missing.Raw);
    }

    [Fact]
    public async Task RetentionMode_DefaultsToItsNameOnCreate()
    {
        var owner = await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, [], 1);
        var project = await PinnedProject.CreateAsync(fixture, owner.Jwt, $"retention-{Guid.NewGuid():N}");

        var created = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, BasePath,
            new { runbook = new { projectId = project.ProjectId, name = "Default retention" } });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);
        created.Data!["runRetentionPolicy"]!["mode"]!.GetValue<string>().ShouldBe("Default");
    }

    [Theory]
    [InlineData("Forever", null, "Forever")]
    [InlineData("Runs", 20, "Runs")]
    [InlineData("Days", 14, "Days")]
    [InlineData(2, 20, "Runs")]
    public async Task RetentionMode_AcceptsNamesAndLegacyNumbersAndReturnsNames(object mode, int? quantity, string expected)
    {
        var owner = await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, [], 1);
        var project = await PinnedProject.CreateAsync(fixture, owner.Jwt, $"retention-{Guid.NewGuid():N}");
        var projectId = project.ProjectId;
        const string name = "Retention";
        var created = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, BasePath,
            new { runbook = new { projectId, name } });
        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);
        var id = created.Data!["id"]!.GetValue<int>();

        var updated = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Put, $"{BasePath}/{id}",
            new { projectId, runbook = new { name, runRetentionPolicy = new { mode, quantity } } });
        updated.Status.ShouldBe(HttpStatusCode.OK, updated.Raw);
        updated.Data!["runRetentionPolicy"]!["mode"]!.GetValue<string>().ShouldBe(expected);

        var read = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get, $"{BasePath}/{id}?projectId={projectId}");
        read.Status.ShouldBe(HttpStatusCode.OK, read.Raw);
        var policy = read.Data!["runRetentionPolicy"]!;
        policy["mode"]!.GetValue<string>().ShouldBe(expected);
        (policy["quantity"]?.GetValue<int>()).ShouldBe(quantity);
    }

    [Fact]
    public async Task ExecutionLifecycleEndpoints_PublishEligibleRunReplayHistoryLogsAndCancel()
    {
        var owner = await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, [], 1);
        var project = await PinnedProject.CreateAsync(fixture, owner.Jwt, $"runbook-exec-{Guid.NewGuid():N}");
        var (environmentId, role) = await SeedEligibleEnvironmentAndMachineAsync();

        var created = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, BasePath,
            new { runbook = new { projectId = project.ProjectId, name = "Lifecycle Runbook" } });
        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);
        var runbookId = created.Data!["id"]!.GetValue<int>();
        var processId = created.Data!["processId"]!.GetValue<int>();

        await SeedInlineScriptStepAsync(processId, role);

        // POST publications
        var published = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post,
            $"{BasePath}/{runbookId}/publications",
            new { id = runbookId, projectId = project.ProjectId });
        published.Status.ShouldBe(HttpStatusCode.OK, published.Raw);
        var snapshotId = published.Data!["id"]!.GetValue<int>();
        published.Data!["version"]!.GetValue<int>().ShouldBe(1);

        // GET eligible-environments
        var eligible = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get,
            $"{BasePath}/{runbookId}/eligible-environments?projectId={project.ProjectId}");
        eligible.Status.ShouldBe(HttpStatusCode.OK, eligible.Raw);
        var envIds = ((JsonArray)eligible.Data!["environments"]!).Select(e => e!["id"]!.GetValue<int>()).ToArray();
        envIds.ShouldContain(environmentId);

        // POST runs (202 Accepted) + Idempotent replay (202 Accepted returning same run)
        var idempotencyKey = Guid.NewGuid();
        var runPayload = new
        {
            id = runbookId,
            projectId = project.ProjectId,
            environmentId,
            expectedSnapshotId = snapshotId,
            idempotencyKey
        };

        var started = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post,
            $"{BasePath}/{runbookId}/runs", runPayload);
        started.Status.ShouldBe(HttpStatusCode.Accepted, started.Raw);
        var runId = started.Data!["id"]!.GetValue<int>();
        var taskId = started.Data!["taskId"]!.GetValue<int>();
        started.Data!["state"]!.GetValue<string>().ShouldBe(TaskState.Pending);

        var replayed = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post,
            $"{BasePath}/{runbookId}/runs", runPayload);
        replayed.Status.ShouldBe(HttpStatusCode.Accepted, replayed.Raw);
        replayed.Data!["id"]!.GetValue<int>().ShouldBe(runId);
        replayed.Data!["taskId"]!.GetValue<int>().ShouldBe(taskId);

        // Reusing the same idempotencyKey with a different expectedSnapshotId returns 409 Conflict (RunbookConflictException)
        var conflictingReplay = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post,
            $"{BasePath}/{runbookId}/runs",
            new
            {
                id = runbookId,
                projectId = project.ProjectId,
                environmentId,
                expectedSnapshotId = snapshotId + 999,
                idempotencyKey
            });
        conflictingReplay.Status.ShouldBe(HttpStatusCode.Conflict, conflictingReplay.Raw);
        conflictingReplay.Code.ShouldBe(409, conflictingReplay.Raw);

        // GET {id}/runs
        var runs = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get,
            $"{BasePath}/{runbookId}/runs?projectId={project.ProjectId}");
        runs.Status.ShouldBe(HttpStatusCode.OK, runs.Raw);
        runs.Data!["totalCount"]!.GetValue<int>().ShouldBe(1);
        ((JsonArray)runs.Data!["items"]!).Single()!["id"]!.GetValue<int>().ShouldBe(runId);

        // GET runs/{runId}
        var runDetail = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get,
            $"{BasePath}/runs/{runId}");
        runDetail.Status.ShouldBe(HttpStatusCode.OK, runDetail.Raw);
        runDetail.Data!["id"]!.GetValue<int>().ShouldBe(runId);
        runDetail.Data!["taskId"]!.GetValue<int>().ShouldBe(taskId);

        // GET runs/{runId}/logs
        var logs = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get,
            $"{BasePath}/runs/{runId}/logs");
        logs.Status.ShouldBe(HttpStatusCode.OK, logs.Raw);
        logs.Data!["items"].ShouldNotBeNull();

        // POST runs/{runId}/cancellation
        var cancelled = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post,
            $"{BasePath}/runs/{runId}/cancellation");
        cancelled.Status.ShouldBe(HttpStatusCode.OK, cancelled.Raw);

        var afterCancel = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get,
            $"{BasePath}/runs/{runId}");
        afterCancel.Status.ShouldBe(HttpStatusCode.OK, afterCancel.Raw);
        afterCancel.Data!["state"]!.GetValue<string>().ShouldBe(TaskState.Cancelled);
    }

    [Fact]
    public async Task GlobalExceptionFilter_MapsRunbookAuthValidationAndConflictErrorsToHttpStatuses()
    {
        var owner = await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, [], 1);
        var viewer = await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.ProjectViewer, [], 1);
        var project = await PinnedProject.CreateAsync(fixture, owner.Jwt, $"runbook-err-{Guid.NewGuid():N}");
        var (environmentId, _) = await SeedEligibleEnvironmentAndMachineAsync();

        // 401 Unauthorized (missing auth headers)
        using (var unauthRequest = new HttpRequestMessage(HttpMethod.Get, $"{BasePath}?projectId={project.ProjectId}"))
        {
            unauthRequest.Headers.Add("X-Space-Id", "1");
            using var unauthResponse = await fixture.Client.SendAsync(unauthRequest);
            unauthResponse.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        // 403 Forbidden (viewer lacks RunbookEdit)
        var forbidden = await viewer.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, BasePath,
            new { runbook = new { projectId = project.ProjectId, name = "Forbidden Runbook" } });
        forbidden.Status.ShouldBe(HttpStatusCode.Forbidden, forbidden.Raw);

        // Create a draft Runbook as owner
        var created = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, BasePath,
            new { runbook = new { projectId = project.ProjectId, name = "Duplicate Check" } });
        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);
        var runbookId = created.Data!["id"]!.GetValue<int>();

        // 409 Conflict (duplicate Runbook name -> RunbookNameConflictException)
        var duplicate = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, BasePath,
            new { runbook = new { projectId = project.ProjectId, name = "  duplicate check  " } });
        duplicate.Status.ShouldBe(HttpStatusCode.Conflict, duplicate.Raw);
        duplicate.Code.ShouldBe(409, duplicate.Raw);

        // 400 Bad Request (RunbookValidationException -> standard errorKind + fieldErrors)
        var unpublishedRun = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post,
            $"{BasePath}/{runbookId}/runs",
            new { id = runbookId, projectId = project.ProjectId, environmentId });
        unpublishedRun.Status.ShouldBe(HttpStatusCode.BadRequest, unpublishedRun.Raw);
        unpublishedRun.Code.ShouldBe(400, unpublishedRun.Raw);
        unpublishedRun.Body!["errorKind"]!.GetValue<string>().ShouldBe("runbook.not_published");
        var fieldErrors = unpublishedRun.Body!["fieldErrors"] as JsonArray;
        fieldErrors.ShouldNotBeNull(unpublishedRun.Raw);
        fieldErrors.ShouldNotBeEmpty(unpublishedRun.Raw);
        fieldErrors[0]!["field"]!.GetValue<string>().ShouldBe("Id");
        fieldErrors[0]!["message"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task CanonicalRunbookOperations_AreAllBindable_AndListRunsHasSingleRouteId()
    {
        var canonical = fixture.Services.GetRequiredService<CanonicalOperations>();
        var catalog = fixture.Services.GetRequiredService<IOperationCatalog>();
        var runbookOps = canonical.All.Where(o => o.OperationId.StartsWith("Runbook_", StringComparison.Ordinal)).ToList();

        runbookOps.ShouldNotBeEmpty();
        runbookOps.ShouldAllBe(o => !o.Derived && o.MessageType != null);
        canonical.ReadOf(canonical.Find("Runbook_Update")).ShouldNotBeNull().OperationId.ShouldBe("Runbook_GetDetail");
        canonical.ReadOf(canonical.Find("Runbook_Delete")).ShouldNotBeNull().OperationId.ShouldBe("Runbook_GetDetail");
        canonical.Find("Runbook_CancelRun").ShouldNotBeNull().Derived.ShouldBeFalse();

        // Issue #14: ListRunsAsync binds GetRunbookRunsRequest directly without a duplicate int id parameter.
        var listRunsMethod = typeof(RunbookController).GetMethod(nameof(RunbookController.ListRunsAsync))!;
        listRunsMethod.GetParameters().Select(p => p.Name).ShouldNotContain("id");

        var listRunsDesc = catalog.Describe("Runbook_ListRuns");
        listRunsDesc.ShouldNotBeNull();
        listRunsDesc.RouteParameters.Select(p => p.Name).ShouldBe(["id"]);
        var inputProps = JsonNode.Parse(listRunsDesc.InputSchema!.Value.GetRawText())!["properties"]!.AsObject();
        inputProps.ContainsKey("id").ShouldBeFalse();

        // Issue #8: shared step operations expose inRunbookContext in the agent catalog.
        var createStepDesc = catalog.Describe("DeploymentStep_CreateDeploymentStep");
        createStepDesc.ShouldNotBeNull();
        createStepDesc.Permissions.ShouldContain(p => p.Name == nameof(Permission.ProcessEdit) && p.InRunbookContext == nameof(Permission.RunbookEdit));

        // Issue #5 + #9: end-to-end HTTP plan preview & apply for Runbook create + step create ($ref) and Runbook/step diffs.
        var owner = await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, [], 1);
        var project = await PinnedProject.CreateAsync(fixture, owner.Jwt, $"runbook-plan-{Guid.NewGuid():N}");
        var rbName = $"HTTP Plan RB {Guid.NewGuid():N}"[..24];

        var planOps = new object[]
        {
            new
            {
                @ref = "rb",
                operationId = "Runbook_Create",
                body = new { runbook = new { projectId = project.ProjectId, name = rbName } }
            },
            new
            {
                @ref = "step1",
                operationId = "DeploymentStep_CreateDeploymentStep",
                routeValues = new Dictionary<string, object> { ["processId"] = new Dictionary<string, string> { ["$ref"] = "rb", ["path"] = "/processId" } },
                body = new
                {
                    projectId = project.ProjectId,
                    runbookId = new Dictionary<string, string> { ["$ref"] = "rb", ["path"] = "/id" },
                    step = new
                    {
                        name = "Planned Step",
                        stepType = "Action",
                        condition = "Success",
                        actions = new[]
                        {
                            new
                            {
                                name = "Inline",
                                actionType = SpecialVariables.ActionTypes.Script,
                                properties = new[]
                                {
                                    new { propertyName = SpecialVariables.Action.ScriptBody, propertyValue = "echo ok" }
                                }
                            }
                        }
                    }
                }
            }
        };

        var preview = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/plans", new { operations = planOps });
        preview.Status.ShouldBe(HttpStatusCode.OK, preview.Raw);
        var token = preview.Data!["token"]!.GetValue<string>();
        token.ShouldNotBeNullOrWhiteSpace();
        preview.Data["operations"]![1]!["permissions"]![0]!["permission"]!.GetValue<string>().ShouldBe(nameof(Permission.RunbookEdit));

        var applied = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/plans/apply", new { token, operations = planOps });
        applied.Status.ShouldBe(HttpStatusCode.OK, applied.Raw);
        var runbookId = applied.Data!["operations"]![0]!["data"]!["id"]!.GetValue<int>();
        applied.Data["operations"]![0]!["data"]!["runRetentionPolicy"]!["mode"]!.GetValue<string>().ShouldBe("Default");
        var processId = applied.Data["operations"]![0]!["data"]!["processId"]!.GetValue<int>();
        var stepId = applied.Data["operations"]![1]!["data"]!["id"]!.GetValue<int>();

        // Verify Runbook update diff + Runbook step update diff + NotFound diff over HTTP.
        var diffPreview = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/plans", new
        {
            operations = new object[]
            {
                new
                {
                    @ref = "upd-rb",
                    operationId = "Runbook_Update",
                    routeValues = new { id = runbookId },
                    body = new { projectId = project.ProjectId, runbook = new { name = $"{rbName} v2", runRetentionPolicy = new { mode = "Runs", quantity = 20 } } }
                },
                new
                {
                    @ref = "upd-step",
                    operationId = "DeploymentStep_UpdateDeploymentStep",
                    routeValues = new { processId, id = stepId },
                    body = new
                    {
                        projectId = project.ProjectId,
                        runbookId,
                        step = new
                        {
                            name = "Planned Step v2",
                            actions = new[]
                            {
                                new
                                {
                                    name = "Inline",
                                    actionType = SpecialVariables.ActionTypes.Script,
                                    properties = new[]
                                    {
                                        new { propertyName = SpecialVariables.Action.ScriptBody, propertyValue = "echo v2" }
                                    }
                                }
                            }
                        }
                    }
                },
                new
                {
                    @ref = "missing-rb",
                    operationId = "Runbook_Update",
                    routeValues = new { id = 999999 },
                    body = new { projectId = project.ProjectId, runbook = new { name = "Missing" } }
                }
            }
        });

        diffPreview.Status.ShouldBe(HttpStatusCode.OK, diffPreview.Raw);
        diffPreview.Data!["operations"]![0]!["diff"]!["available"]!.GetValue<bool>().ShouldBeTrue(diffPreview.Raw);
        diffPreview.Data["operations"]![1]!["diff"]!["available"]!.GetValue<bool>().ShouldBeTrue(diffPreview.Raw);
        diffPreview.Data["operations"]![2]!["diff"]!["available"]!.GetValue<bool>().ShouldBeFalse(diffPreview.Raw);
        diffPreview.Data["operations"]![2]!["diff"]!["unavailableReason"]!.GetValue<string>().ShouldBe("NotFound", diffPreview.Raw);
    }

    private async Task<(int EnvironmentId, string Role)> SeedEligibleEnvironmentAndMachineAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var role = $"runbook-api-role-{suffix}";
        var envId = 0;

        await fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var env = new DeploymentEnvironment
            {
                SpaceId = 1,
                Name = $"runbook-api-env-{suffix}",
                Slug = $"runbook-api-env-{suffix}"
            };
            await repository.InsertAsync(env);
            await unitOfWork.SaveChangesAsync();
            envId = env.Id;

            var machine = new Machine
            {
                SpaceId = 1,
                Name = $"runbook-api-machine-{suffix}",
                Slug = $"runbook-api-machine-{suffix}",
                IsDisabled = false,
                HealthStatus = MachineHealthStatus.Healthy,
                Roles = $"[\"{role}\"]",
                EnvironmentIds = $"[{env.Id}]",
                Endpoint = "{\"CommunicationStyle\":\"TentacleListening\",\"Uri\":\"https://localhost:10933/\",\"Thumbprint\":\"AABBCCDDEEFF00112233445566778899AABBCCDD\"}"
            };
            await repository.InsertAsync(machine);
            await unitOfWork.SaveChangesAsync();
        });

        return (envId, role);
    }

    private Task SeedInlineScriptStepAsync(int processId, string targetRole) =>
        fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var step = new DeploymentStep
            {
                ProcessId = processId,
                StepOrder = 1,
                Name = "Run script",
                StepType = "Action",
                Condition = "Success",
                StartTrigger = string.Empty,
                PackageRequirement = string.Empty
            };
            await repository.InsertAsync(step);
            await unitOfWork.SaveChangesAsync();

            await repository.InsertAsync(new DeploymentStepProperty
            {
                StepId = step.Id,
                PropertyName = SpecialVariables.Step.TargetRoles,
                PropertyValue = targetRole
            });

            var action = new DeploymentAction
            {
                StepId = step.Id,
                ActionOrder = 1,
                Name = "Inline Bash",
                ActionType = SpecialVariables.ActionTypes.Script,
                IsDisabled = false,
                IsRequired = true
            };
            await repository.InsertAsync(action);
            await unitOfWork.SaveChangesAsync();

            await repository.InsertAllAsync(new[]
            {
                new DeploymentActionProperty { ActionId = action.Id, PropertyName = SpecialVariables.Action.ScriptSource, PropertyValue = "Inline" },
                new DeploymentActionProperty { ActionId = action.Id, PropertyName = SpecialVariables.Action.ScriptSyntax, PropertyValue = "Bash" },
                new DeploymentActionProperty { ActionId = action.Id, PropertyName = SpecialVariables.Action.ScriptBody, PropertyValue = "echo hello" }
            });
            await unitOfWork.SaveChangesAsync();
        });
}
