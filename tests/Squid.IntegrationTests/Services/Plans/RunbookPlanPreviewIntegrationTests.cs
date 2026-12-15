using System.Security.Claims;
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
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Plans;

namespace Squid.IntegrationTests.Services.Plans;

public class RunbookPlanPreviewIntegrationTests : IntegrationTestBase<RunbookPlanPreviewIntegrationTests>
{
    private const int RunbookEditor = 7401;
    private const int ProcessEditor = 7402;

    private static readonly RecordingCacheManager Cache = new();

    public RunbookPlanPreviewIntegrationTests()
        : base("RunbookPlanPreview", "squid_it_runbook_plan_preview", Register)
    {
    }

    private sealed record World(int ProjectId, int ProjectProcessId, int ProjectStepId, int RunbookId, int RunbookProcessId, int RunbookStepId, int ProtectedEnvironmentId);

    [Fact]
    public async Task RunbookEditOnly_PreviewingProjectDeploymentStepWithRunbookId_IsBlockedBeforeRichPreview_AndLegitimateRunbookEditSucceeds()
    {
        var world = await SeedAsync();

        var crossContextCommand = BuildUpdateStepCommand(world.ProjectStepId, world.ProjectProcessId, world.ProjectId, world.RunbookId);
        var crossPlan = await PreviewAsync(RunbookEditor, "cross", crossContextCommand);

        crossPlan.Token.ShouldBeNull();
        var crossOp = crossPlan.Operations.Single();
        crossOp.Outcome.ShouldBe(PlanOperationOutcome.Blocked);
        crossOp.Blockers.ShouldNotBeEmpty();
        crossOp.RiskReasons.ShouldBeEmpty("ProcessContextSpecification must reject cross-context edits before DryRun halts and UpdateDeploymentStepPreviewer leaks protected environments");
        crossOp.Permissions.Select(p => (p.Permission, p.Granted)).ShouldBe([(Permission.RunbookEdit.ToString(), true)]);

        var validRunbookCommand = BuildUpdateStepCommand(world.RunbookStepId, world.RunbookProcessId, world.ProjectId, world.RunbookId);
        var validPlan = await PreviewAsync(RunbookEditor, "valid", validRunbookCommand);

        validPlan.Token.ShouldNotBeNullOrEmpty();
        var validOp = validPlan.Operations.Single();
        validOp.Outcome.ShouldBe(PlanOperationOutcome.Ready);
        validOp.Blockers.ShouldBeEmpty();
        validOp.Permissions.Select(p => (p.Permission, p.Granted)).ShouldBe([(Permission.RunbookEdit.ToString(), true)]);
    }

    [Fact]
    public async Task ProcessEditOnly_PreviewingRunbookStepWithoutRunbookId_IsBlockedBeforeRichPreview()
    {
        var world = await SeedAsync();

        var crossContextCommand = BuildUpdateStepCommand(world.RunbookStepId, world.RunbookProcessId, world.ProjectId, runbookId: null);
        var plan = await PreviewAsync(ProcessEditor, "cross", crossContextCommand);

        plan.Token.ShouldBeNull();
        var op = plan.Operations.Single();
        op.Outcome.ShouldBe(PlanOperationOutcome.Blocked);
        op.Blockers.ShouldNotBeEmpty();
        op.RiskReasons.ShouldBeEmpty("ProcessContextSpecification must reject Runbook step edits without RunbookId before UpdateDeploymentStepPreviewer leaks protected environments");
        op.Permissions.Select(p => (p.Permission, p.Granted)).ShouldBe([(Permission.ProcessEdit.ToString(), true)]);
    }

    [Fact]
    public async Task ProcessEditOnly_PreviewingCanonicalDeleteOfRunbookStepUnderProjectProcess_IsBlocked()
    {
        var world = await SeedAsync();

        var crossContextDelete = new DeleteDeploymentStepCommand
        {
            ProcessId = world.ProjectProcessId,
            ProjectId = world.ProjectId,
            SpaceId = 1,
            Ids = [world.RunbookStepId]
        };

        var plan = await PreviewOperationAsync(
            ProcessEditor,
            "cross-delete",
            new BoundOperation(crossContextDelete, "DELETE", typeof(DeleteDeploymentStepResponse), ["ProcessId", "Ids"], []));

        plan.Token.ShouldBeNull();
        var op = plan.Operations.Single();
        op.Outcome.ShouldBe(PlanOperationOutcome.Blocked);
        op.Blockers.ShouldNotBeEmpty();
        op.Permissions.Select(p => (p.Permission, p.Granted)).ShouldBe([(Permission.ProcessEdit.ToString(), true)]);
    }

    [Fact]
    public async Task UpdateRunbook_WithProtectedAllowedEnvironment_ReportsProtectedEnvironmentRiskReason()
    {
        var world = await SeedAsync();

        var command = new UpdateRunbookCommand
        {
            Id = world.RunbookId,
            ProjectId = world.ProjectId,
            SpaceId = 1,
            Runbook = new UpdateRunbookModel
            {
                Name = "Updated Runbook",
                AllowedEnvironmentIds = [world.ProtectedEnvironmentId]
            }
        };

        var reasons = await Run<IProtectedEnvironmentReasons, List<PlanRiskReasonDto>>(
            lookup => lookup.OfMessageAsync([1], command, CancellationToken.None));

        var reason = reasons.ShouldHaveSingleItem();
        reason.Code.ShouldBe(PlanRiskReasonDto.ProtectedEnvironment);
        reason.EnvironmentId.ShouldBe(world.ProtectedEnvironmentId);
    }

    private static UpdateDeploymentStepCommand BuildUpdateStepCommand(int stepId, int processId, int projectId, int? runbookId) => new()
    {
        Id = stepId,
        ProcessId = processId,
        ProjectId = projectId,
        RunbookId = runbookId,
        SpaceId = 1,
        Step = new CreateOrUpdateDeploymentStepModel
        {
            Name = "Updated step",
            Actions =
            [
                new CreateOrUpdateDeploymentActionModel
                {
                    Name = "Updated action",
                    ActionType = SpecialVariables.ActionTypes.Script,
                    Properties =
                    [
                        new ActionPropertyModel { PropertyName = SpecialVariables.Action.ScriptBody, PropertyValue = "echo hi" }
                    ]
                }
            ]
        }
    };

    private async Task<World> SeedAsync()
    {
        World world = null;

        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repo, uow, db) =>
        {
            var builder = new TestDataBuilder(repo, uow);
            var suffix = Guid.NewGuid().ToString("N")[..8];
            var lifecycle = await builder.CreateLifecycleAsync($"LC {suffix}");
            var group = await builder.CreateProjectGroupAsync($"PG {suffix}");
            var protectedEnv = await builder.CreateEnvironmentAsync($"Prod {suffix}");
            protectedEnv.IsProtected = true;
            db.Update(protectedEnv);

            var projectProcess = await builder.CreateDeploymentProcessAsync();
            var projectStep = await builder.CreateDeploymentStepAsync(projectProcess.Id, 1, "Project Step");
            var projectAction = await builder.CreateDeploymentActionAsync(projectStep.Id, 1, "Project Action", SpecialVariables.ActionTypes.Script);
            await builder.CreateActionPropertiesAsync(projectAction.Id, (SpecialVariables.Action.ScriptBody, "echo project"));

            var project = await builder.CreateProjectAsync(0, projectProcess.Id, group.Id, lifecycle.Id, $"Project {suffix}");
            projectProcess.ProjectId = project.Id;
            db.Update(projectProcess);

            var runbook = await builder.CreateRunbookAsync(project.Id, spaceId: 1, name: $"RB {suffix}");
            var runbookStep = await builder.CreateDeploymentStepAsync(runbook.ProcessId, 1, "Runbook Step");
            var runbookAction = await builder.CreateDeploymentActionAsync(runbookStep.Id, 1, "Runbook Action", SpecialVariables.ActionTypes.Script);
            await builder.CreateActionPropertiesAsync(runbookAction.Id, (SpecialVariables.Action.ScriptBody, "echo runbook"));

            db.Set<ActionEnvironment>().Add(new ActionEnvironment { ActionId = projectAction.Id, EnvironmentId = protectedEnv.Id });
            db.Set<ActionEnvironment>().Add(new ActionEnvironment { ActionId = runbookAction.Id, EnvironmentId = protectedEnv.Id });
            await db.SaveChangesAsync();

            world = new World(project.Id, projectProcess.Id, projectStep.Id, runbook.Id, runbook.ProcessId, runbookStep.Id, protectedEnv.Id);
        });

        await EnsureRoleGrantedAsync(RunbookEditor, "runbook-edit-only", Permission.RunbookEdit);
        await EnsureRoleGrantedAsync(ProcessEditor, "process-edit-only", Permission.ProcessEdit);

        return world;
    }

    private async Task EnsureRoleGrantedAsync(int userId, string roleName, Permission permission)
    {
        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider, IRepository>(async (teams, roles, scopedRoles, repo) =>
        {
            var existing = await repo.QueryNoTracking<TeamMember>(m => m.UserId == userId).AnyAsync();
            if (existing) return;

            var role = new UserRole { Name = roleName, IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, [permission.ToString()]);

            var team = new Team { Name = $"{roleName}-team", SpaceId = 1 };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId });
            await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = 1 });
        });
    }

    private Task<PlanDto> PreviewAsync(int userId, string opId, UpdateDeploymentStepCommand command) =>
        PreviewOperationAsync(userId, opId, new BoundOperation(command, "PUT", typeof(UpdateDeploymentStepResponse), ["Id"], []));

    private async Task<PlanDto> PreviewOperationAsync(int userId, string opId, BoundOperation bound)
    {
        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, userId.ToString())],
                AuthenticationSchemeConstants.JwtSessionAuthenticationType))
        };

        try
        {
            var request = new CreatePlanRequest
            {
                SpaceId = 1,
                Operations = [new PlanOperationDto { Ref = opId, OperationId = opId }]
            };
            var binder = new SingleOpBinder(opId, bound);
            var response = await Run<IMediator, CreatePlanResponse>(
                m => m.RequestAsync<CreatePlanRequest, CreatePlanResponse>(request),
                builder =>
                {
                    builder.RegisterInstance<ICurrentUser>(new Caller(userId)).SingleInstance();
                    builder.RegisterInstance<IOperationBinder>(binder).SingleInstance();
                });

            return response.Data;
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private sealed class SingleOpBinder(string opId, BoundOperation bound) : IOperationBinder
    {
        public BoundOperation Bind(PlanOperationDto operation)
            => operation.OperationId == opId ? bound : throw new InvalidOperationException($"Unexpected op {operation.OperationId}");
    }

    private sealed class Caller(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"runbook-plan-caller-{id}";
        public bool IsInternal => false;
    }

    private static void Register(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "squid-integration-runbook-plan-preview-key" })
            .Build();

        builder.RegisterInstance(new JwtSymmetricKeySetting(configuration)).AsSelf();
        builder.RegisterInstance(Cache).As<ICacheManager>();
        builder.RegisterInstance(new Moq.Mock<IUserTokenService>().Object).As<IUserTokenService>();
    }
}
