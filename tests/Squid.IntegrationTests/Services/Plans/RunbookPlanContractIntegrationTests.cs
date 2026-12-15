using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Caching;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Teams;
using Squid.Core.Settings.Authentication;
using Squid.IntegrationTests.Helpers;
using Squid.IntegrationTests.Services.Account;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Commands.Plans;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Deployments.Process.Step;
using Squid.Message.Requests.Deployments.Runbook;
using Squid.Message.Requests.Plans;

namespace Squid.IntegrationTests.Services.Plans;

public class RunbookPlanContractIntegrationTests : IntegrationTestBase<RunbookPlanContractIntegrationTests>
{
    private const int RunbookEditOnlyUser = 7501;
    private const int RunbookEditorAndViewerUser = 7502;

    private static readonly RecordingCacheManager Cache = new();

    public RunbookPlanContractIntegrationTests()
        : base("RunbookPlanContract", "squid_it_runbook_plan_contract", Register)
    {
    }

    private sealed record World(int ProjectId, int RunbookId, int RunbookProcessId, int RunbookStepId);

    [Fact]
    public async Task RunbookEditOnly_MultiStepPlanCreatingRunbookAndStepWithRefs_PreviewsAndAppliesCleanly()
    {
        var world = await SeedAsync();
        var runbookName = $"Planned RB {Guid.NewGuid():N}"[..24];

        var operations = new List<PlanOperationDto>
        {
            new()
            {
                Ref = "rb",
                OperationId = "Runbook_Create",
                Body = JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    runbook = new { projectId = world.ProjectId, name = runbookName }
                })).RootElement
            },
            new()
            {
                Ref = "step1",
                OperationId = "DeploymentStep_CreateDeploymentStep",
                RouteValues = new Dictionary<string, JsonElement>
                {
                    ["processId"] = JsonDocument.Parse("""{"$ref":"rb","path":"/processId"}""").RootElement
                },
                Body = JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    projectId = world.ProjectId,
                    runbookId = new Dictionary<string, string> { ["$ref"] = "rb", ["path"] = "/id" },
                    step = new
                    {
                        name = "Initial Step",
                        stepType = "Action",
                        condition = "Success",
                        actions = new[]
                        {
                            new
                            {
                                name = "Run Script",
                                actionType = SpecialVariables.ActionTypes.Script,
                                properties = new[]
                                {
                                    new { propertyName = SpecialVariables.Action.ScriptBody, propertyValue = "echo hello" }
                                }
                            }
                        }
                    }
                })).RootElement
            }
        };

        var binder = new RunbookTestBinder();
        var preview = await PreviewAsync(RunbookEditOnlyUser, binder, operations);

        preview.Token.ShouldNotBeNullOrEmpty("multi-step Runbook create + step create with $ref must not be blocked by ProcessEdit");
        preview.Operations.Count.ShouldBe(2);

        var createOp = preview.Operations[0];
        createOp.Outcome.ShouldBe(PlanOperationOutcome.Ready);
        createOp.Blockers.ShouldBeEmpty();
        createOp.Permissions.Select(p => (p.Permission, p.Granted)).ShouldBe([(nameof(Permission.RunbookEdit), true)]);

        var stepOp = preview.Operations[1];
        stepOp.Outcome.ShouldBe(PlanOperationOutcome.Deferred);
        stepOp.Blockers.ShouldBeEmpty();
        stepOp.Permissions.Select(p => (p.Permission, p.Granted)).ShouldBe([(nameof(Permission.RunbookEdit), true)]);
        stepOp.Deferred.ShouldContain(d => d.Field == "/runbookId");
        stepOp.Deferred.ShouldContain(d => d.Field == "/processId");

        var applied = await ApplyAsync(RunbookEditOnlyUser, binder, preview.Token, operations);

        applied.Status.ShouldBe(PlanApplyStatus.Applied);
        applied.Operations.Select(o => o.Status).ShouldBe([PlanOperationStatus.Applied, PlanOperationStatus.Applied]);

        await Run<SquidDbContext>(async db =>
        {
            var createdRunbook = await db.Set<Runbook>().SingleAsync(r => r.Name == runbookName);
            var createdSteps = await db.Set<DeploymentStep>().Where(s => s.ProcessId == createdRunbook.ProcessId).ToListAsync();
            createdSteps.ShouldHaveSingleItem().Name.ShouldBe("Initial Step");
        });
    }

    [Fact]
    public async Task RunbookEditorAndViewer_PlanDiffs_SucceedForRunbookStepsAndRunbooks_AndMapNotFoundCleanly()
    {
        var world = await SeedAsync();
        var binder = new RunbookTestBinder();

        var operations = new List<PlanOperationDto>
        {
            new()
            {
                Ref = "update-step",
                OperationId = "DeploymentStep_UpdateDeploymentStep",
                RouteValues = new Dictionary<string, JsonElement>
                {
                    ["processId"] = JsonDocument.Parse(world.RunbookProcessId.ToString()).RootElement,
                    ["id"] = JsonDocument.Parse(world.RunbookStepId.ToString()).RootElement
                },
                Body = JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    projectId = world.ProjectId,
                    runbookId = world.RunbookId,
                    step = new
                    {
                        name = "Renamed Runbook Step",
                        actions = new[]
                        {
                            new
                            {
                                name = "Runbook Action",
                                actionType = SpecialVariables.ActionTypes.Script,
                                properties = new[]
                                {
                                    new { propertyName = SpecialVariables.Action.ScriptBody, propertyValue = "echo updated" }
                                }
                            }
                        }
                    }
                })).RootElement
            },
            new()
            {
                Ref = "update-runbook",
                OperationId = "Runbook_Update",
                RouteValues = new Dictionary<string, JsonElement>
                {
                    ["id"] = JsonDocument.Parse(world.RunbookId.ToString()).RootElement
                },
                Body = JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    projectId = world.ProjectId,
                    runbook = new { name = "Updated Runbook Name" }
                })).RootElement
            },
            new()
            {
                Ref = "missing-runbook",
                OperationId = "Runbook_Update",
                RouteValues = new Dictionary<string, JsonElement>
                {
                    ["id"] = JsonDocument.Parse("999999").RootElement
                },
                Body = JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    projectId = world.ProjectId,
                    runbook = new { name = "Does Not Exist" }
                })).RootElement
            },
            new()
            {
                Ref = "missing-step",
                OperationId = "DeploymentStep_UpdateDeploymentStep",
                RouteValues = new Dictionary<string, JsonElement>
                {
                    ["processId"] = JsonDocument.Parse(world.RunbookProcessId.ToString()).RootElement,
                    ["id"] = JsonDocument.Parse("999999").RootElement
                },
                Body = JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    projectId = world.ProjectId,
                    runbookId = world.RunbookId,
                    step = new
                    {
                        name = "Missing Step",
                        actions = new[]
                        {
                            new
                            {
                                name = "Action",
                                actionType = SpecialVariables.ActionTypes.Script,
                                properties = new[]
                                {
                                    new { propertyName = SpecialVariables.Action.ScriptBody, propertyValue = "echo missing" }
                                }
                            }
                        }
                    }
                })).RootElement
            }
        };

        var preview = await PreviewAsync(RunbookEditorAndViewerUser, binder, operations);

        var updateStepOp = preview.Operations[0];
        updateStepOp.Outcome.ShouldBe(PlanOperationOutcome.Ready);
        updateStepOp.Diff.ShouldNotBeNull();
        updateStepOp.Diff.Available.ShouldBeTrue($"Expected available diff for Runbook step update, got {updateStepOp.Diff.UnavailableReason}");

        var updateRunbookOp = preview.Operations[1];
        updateRunbookOp.Outcome.ShouldBe(PlanOperationOutcome.Ready);
        updateRunbookOp.Diff.ShouldNotBeNull();
        updateRunbookOp.Diff.Available.ShouldBeTrue($"Expected available diff for Runbook update, got {updateRunbookOp.Diff.UnavailableReason}");

        var missingRunbookOp = preview.Operations[2];
        missingRunbookOp.Diff.ShouldNotBeNull();
        missingRunbookOp.Diff.Available.ShouldBeFalse();
        missingRunbookOp.Diff.UnavailableReason.ShouldBe(PlanDiffDto.NotFound);

        var missingStepOp = preview.Operations[3];
        missingStepOp.Diff.ShouldNotBeNull();
        missingStepOp.Diff.Available.ShouldBeFalse();
        missingStepOp.Diff.UnavailableReason.ShouldBe(PlanDiffDto.NotFound);
    }

    private async Task<World> SeedAsync()
    {
        World world = null;

        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repo, uow, db) =>
        {
            var builder = new TestDataBuilder(repo, uow);
            var suffix = Guid.NewGuid().ToString("N")[..8];
            var lifecycle = await builder.CreateLifecycleAsync($"LC {suffix}");
            var group = await builder.CreateProjectGroupAsync($"PG {suffix}");
            var projectProcess = await builder.CreateDeploymentProcessAsync();
            var project = await builder.CreateProjectAsync(0, projectProcess.Id, group.Id, lifecycle.Id, $"Project {suffix}");
            projectProcess.ProjectId = project.Id;
            db.Update(projectProcess);

            var runbook = await builder.CreateRunbookAsync(project.Id, spaceId: 1, name: $"RB {suffix}");
            var runbookStep = await builder.CreateDeploymentStepAsync(runbook.ProcessId, 1, "Runbook Step");
            var runbookAction = await builder.CreateDeploymentActionAsync(runbookStep.Id, 1, "Runbook Action", SpecialVariables.ActionTypes.Script);
            await builder.CreateActionPropertiesAsync(runbookAction.Id, (SpecialVariables.Action.ScriptBody, "echo runbook"));
            await db.SaveChangesAsync();

            world = new World(project.Id, runbook.Id, runbook.ProcessId, runbookStep.Id);
        });

        await EnsureRoleGrantedAsync(RunbookEditOnlyUser, "rb-contract-edit-only", Permission.RunbookEdit);
        await EnsureRoleGrantedAsync(RunbookEditorAndViewerUser, "rb-contract-edit-view", Permission.RunbookEdit, Permission.RunbookView);

        return world;
    }

    private async Task EnsureRoleGrantedAsync(int userId, string roleName, params Permission[] permissions)
    {
        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider, IRepository>(async (teams, roles, scopedRoles, repo) =>
        {
            if (await repo.QueryNoTracking<TeamMember>(m => m.UserId == userId).AnyAsync()) return;

            var role = new UserRole { Name = roleName, IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, permissions.Select(p => p.ToString()).ToList());

            var team = new Team { Name = $"{roleName}-team", SpaceId = 1 };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId });
            await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = 1 });
        });
    }

    private async Task<PlanDto> PreviewAsync(int userId, IOperationBinder binder, List<PlanOperationDto> operations)
    {
        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();
        accessor.HttpContext = HttpContextFor(userId);

        try
        {
            var request = new CreatePlanRequest { SpaceId = 1, Operations = operations };
            var response = await Run<IMediator, CreatePlanResponse>(
                m => m.RequestAsync<CreatePlanRequest, CreatePlanResponse>(request),
                builder =>
                {
                    builder.RegisterInstance<ICurrentUser>(new Caller(userId)).SingleInstance();
                    builder.RegisterInstance(binder).As<IOperationBinder>().SingleInstance();
                });

            return response.Data;
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private async Task<ApplyPlanResultDto> ApplyAsync(int userId, IOperationBinder binder, string token, List<PlanOperationDto> operations)
    {
        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();
        accessor.HttpContext = HttpContextFor(userId);

        try
        {
            var command = new ApplyPlanCommand { SpaceId = 1, Token = token, Operations = operations };
            var response = await Run<IMediator, ApplyPlanResponse>(
                m => m.SendAsync<ApplyPlanCommand, ApplyPlanResponse>(command),
                builder =>
                {
                    builder.RegisterInstance<ICurrentUser>(new Caller(userId)).SingleInstance();
                    builder.RegisterInstance(binder).As<IOperationBinder>().SingleInstance();
                });

            return response.Data;
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static DefaultHttpContext HttpContextFor(int userId) => new()
    {
        User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString())],
            AuthenticationSchemeConstants.JwtSessionAuthenticationType))
    };

    private sealed class RunbookTestBinder : IOperationBinder
    {
        private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web);

        public BoundOperation Bind(PlanOperationDto operation)
        {
            var refs = new List<PlanReferenceSite>();

            return operation.OperationId switch
            {
                "Runbook_Create" => new BoundOperation(
                    Deserialize<CreateRunbookCommand>(operation, refs),
                    "POST",
                    typeof(CreateRunbookResponse),
                    [],
                    refs),

                "Runbook_Update" => BindUpdateRunbook(operation, refs),

                "DeploymentStep_CreateDeploymentStep" => BindCreateStep(operation, refs),

                "DeploymentStep_UpdateDeploymentStep" => BindUpdateStep(operation, refs),

                _ => throw new InvalidOperationException($"Unexpected operation {operation.OperationId}")
            };
        }

        private static BoundOperation BindUpdateRunbook(PlanOperationDto operation, List<PlanReferenceSite> refs)
        {
            var cmd = Deserialize<UpdateRunbookCommand>(operation, refs);
            var id = ReadRouteInt(operation, "id", refs, "/id");
            cmd.Id = id;

            var read = new GetRunbookRequest { Id = id, ProjectId = cmd.ProjectId };
            var readOp = new BoundOperation(read, "GET", typeof(GetRunbookResponse), ["Id"], []);

            return new BoundOperation(cmd, "PUT", typeof(UpdateRunbookResponse), ["Id"], refs, readOp);
        }

        private static BoundOperation BindCreateStep(PlanOperationDto operation, List<PlanReferenceSite> refs)
        {
            var cmd = Deserialize<CreateDeploymentStepCommand>(operation, refs);
            cmd.ProcessId = ReadRouteInt(operation, "processId", refs, "/processId");

            return new BoundOperation(cmd, "POST", typeof(CreateDeploymentStepResponse), ["ProcessId"], refs);
        }

        private static BoundOperation BindUpdateStep(PlanOperationDto operation, List<PlanReferenceSite> refs)
        {
            var cmd = Deserialize<UpdateDeploymentStepCommand>(operation, refs);
            var processId = ReadRouteInt(operation, "processId", refs, "/processId");
            var id = ReadRouteInt(operation, "id", refs, "/id");
            cmd.ProcessId = processId;
            cmd.Id = id;

            var read = new GetDeploymentStepRequest { Id = id, ProcessId = processId, RunbookId = cmd.RunbookId, ProjectId = cmd.ProjectId };
            var readOp = new BoundOperation(read, "GET", typeof(GetDeploymentStepResponse), ["ProcessId", "Id"], []);

            return new BoundOperation(cmd, "PUT", typeof(UpdateDeploymentStepResponse), ["ProcessId", "Id"], refs, readOp);
        }

        private static T Deserialize<T>(PlanOperationDto operation, List<PlanReferenceSite> refs) where T : new()
        {
            if (operation.Body is not { ValueKind: JsonValueKind.Object } body) return new T();

            var node = PlanReferences.WithPlaceholders(System.Text.Json.Nodes.JsonNode.Parse(body.GetRawText()), typeof(T), string.Empty, refs);
            return node.Deserialize<T>(WebOptions) ?? new T();
        }

        private static int ReadRouteInt(PlanOperationDto operation, string name, List<PlanReferenceSite> refs, string pointer)
        {
            var element = operation.RouteValues[name];
            if (PlanReferences.TryReference(JsonSerializer.SerializeToNode(element), out var r, out var path))
            {
                refs.Add(new PlanReferenceSite(pointer, r, path));
                return 0;
            }

            return element.ValueKind == JsonValueKind.String ? int.Parse(element.GetString()!) : element.GetInt32();
        }
    }

    private sealed class Caller(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"runbook-plan-contract-caller-{id}";
        public bool IsInternal => false;
    }

    private static void Register(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "squid-integration-runbook-plan-contract-key" })
            .Build();

        builder.RegisterInstance(new JwtSymmetricKeySetting(configuration)).AsSelf();
        builder.RegisterInstance(Cache).As<ICacheManager>();
        builder.RegisterInstance(new Moq.Mock<IUserTokenService>().Object).As<IUserTokenService>();
    }
}
