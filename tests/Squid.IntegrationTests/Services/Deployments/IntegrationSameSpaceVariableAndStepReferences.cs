using System.Threading;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Process.Step;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;
using VariableEntity = Squid.Core.Persistence.Entities.Deployments.Variable;

namespace Squid.IntegrationTests.Services.Deployments;

/// <summary>
/// Real Postgres, real DI: a variable set of space 1 may only scope its variables to environments, machines, channels, deployment actions
/// and deployment processes of space 1, and a step of a space-1 process may only name environments (run in / skip in) and channels of
/// space 1. A resource of another space or one that does not exist is refused with only the bad ids named and nothing written; what a
/// record already stores keeps saving while the write adds no new bad reference; roles and names are not ids and are never looked up. A save
/// looks each kind up once, however many variables it holds.
/// </summary>
public class IntegrationSameSpaceVariableAndStepReferences : IntegrationTestBase<IntegrationSameSpaceVariableAndStepReferences>
{
    private const int SpaceId = 1;
    private const int OtherSpaceId = 2;
    private const int Missing = 987654;

    private sealed record SpaceWorld(int Environment, int Machine, int Channel, int Process, int Step, int Action, int VariableSet);

    public IntegrationSameSpaceVariableAndStepReferences() : base("SameSpaceVariableAndStepReferences", "squid_it_same_space_variable_step_references")
    {
    }

    // ── World ────────────────────────────────────────────────────────────────

    // Built by the shared builder (which writes space 1), then every row moved to the target space before anything reads it.
    private async Task<SpaceWorld> SeedSpaceAsync(int spaceId)
    {
        SpaceWorld world = null;

        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var suffix = Guid.NewGuid().ToString("N");
            var lifecycle = await builder.CreateLifecycleAsync($"Lifecycle {suffix}");
            var group = await builder.CreateProjectGroupAsync($"Group {suffix}");
            var environment = await builder.CreateEnvironmentAsync($"Environment {suffix}");
            var project = await builder.CreateProjectAsync(0, 0, group.Id, lifecycle.Id, $"Project {suffix}");
            var process = await AddAsync(db, new DeploymentProcess { ProjectId = project.Id, Version = 1, SpaceId = 1, LastModifiedDate = DateTimeOffset.UtcNow });
            var step = await builder.CreateDeploymentStepAsync(process.Id, 1, $"Step {suffix}");
            var action = await builder.CreateDeploymentActionAsync(step.Id, 1, $"Action {suffix}");
            var channel = await db.Set<Channel>().SingleAsync(c => c.ProjectId == project.Id);
            var variableSet = await builder.CreateVariableSetAsync(VariableSetOwnerType.Project, project.Id);
            var machine = await builder.CreateMachineAsync(environment.Id, $"Machine {suffix}");

            project.DeploymentProcessId = process.Id;
            project.VariableSetId = variableSet.Id;

            foreach (var row in new object[] { lifecycle, group, environment, project, process, channel, variableSet, machine }) db.Entry(row).Property("SpaceId").CurrentValue = spaceId;

            await db.SaveChangesAsync();

            world = new SpaceWorld(environment.Id, machine.Id, channel.Id, process.Id, step.Id, action.Id, variableSet.Id);
        });

        return world;
    }

    private static async Task<T> AddAsync<T>(SquidDbContext db, T entity) where T : class
    {
        db.Set<T>().Add(entity);
        await db.SaveChangesAsync();

        return entity;
    }

    private async Task<(SpaceWorld Own, SpaceWorld Foreign)> GivenSpacesAsync() => (await SeedSpaceAsync(SpaceId), await SeedSpaceAsync(OtherSpaceId));

    private static string Refusal(string kind, params int[] ids) => $"{kind} {string.Join(", ", ids)} not found in space {SpaceId}";

    // ── Variables ────────────────────────────────────────────────────────────

    public static TheoryData<VariableScopeType, string> IdScopes() => new()
    {
        { VariableScopeType.Environment, "Environment" },
        { VariableScopeType.Machine, "Machine" },
        { VariableScopeType.Channel, "Channel" },
        { VariableScopeType.Action, "DeploymentAction" },
        { VariableScopeType.Process, "DeploymentProcess" }
    };

    private static int ResourceOf(SpaceWorld world, VariableScopeType type) => type switch
    {
        VariableScopeType.Environment => world.Environment,
        VariableScopeType.Machine => world.Machine,
        VariableScopeType.Channel => world.Channel,
        VariableScopeType.Action => world.Action,
        _ => world.Process
    };

    private static VariableModel Scoped(string name, params (VariableScopeType Type, string Value)[] scopes) => new() { Name = name, Value = "v", Type = VariableType.String, Scopes = scopes.Select(s => new VariableScopeModel { ScopeType = s.Type, ScopeValue = s.Value }).ToList() };

    private static VariableModel Scoped(string name, VariableScopeType type, params int[] ids) => Scoped(name, ids.Select(id => (type, id.ToString())).ToArray());

    private static CreateVariableSetCommand CreateSet(string name, params VariableModel[] variables) => new() { SpaceId = SpaceId, Name = name, OwnerType = VariableSetOwnerType.LibraryVariableSet, Variables = variables.ToList() };

    private static UpdateVariableSetCommand UpdateSet(int id, params VariableModel[] variables) => new() { Id = id, Name = $"set-{Guid.NewGuid():N}", OwnerType = VariableSetOwnerType.Project, Variables = variables.ToList() };

    private Task<List<(VariableScopeType, string)>> StoredScopesAsync(int variableSetId) => Run<SquidDbContext, List<(VariableScopeType, string)>>(async db => (await (from scope in db.Set<VariableScope>().AsNoTracking() join variable in db.Set<VariableEntity>().AsNoTracking() on scope.VariableId equals variable.Id where variable.VariableSetId == variableSetId select new { scope.ScopeType, scope.ScopeValue }).ToListAsync()).Select(s => (s.ScopeType, s.ScopeValue)).ToList());

    private Task<int> VariableCountAsync(int variableSetId) => Run<IRepository, int>(r => r.QueryNoTracking<VariableEntity>(v => v.VariableSetId == variableSetId).CountAsync());

    [Theory]
    [MemberData(nameof(IdScopes))]
    public async Task VariableSet_ScopedToAResourceOfAnotherSpace_IsRefusedOnCreateAndUpdate_AndWritesNothing(VariableScopeType type, string kind)
    {
        var (own, foreign) = await GivenSpacesAsync();
        var refusedName = $"refused-{Guid.NewGuid():N}";

        var refusedCreate = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IVariableService>(s => s.CreateVariableSetAsync(CreateSet(refusedName, Scoped("a", type, ResourceOf(own, type), ResourceOf(foreign, type))), CancellationToken.None)));
        var refusedUpdate = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IVariableService>(s => s.UpdateVariableSetAsync(UpdateSet(own.VariableSet, Scoped("a", type, ResourceOf(foreign, type))), CancellationToken.None)));

        refusedCreate.Message.ShouldBe(Refusal(kind, ResourceOf(foreign, type)));
        refusedUpdate.Message.ShouldBe(Refusal(kind, ResourceOf(foreign, type)));
        (await Run<IRepository, bool>(r => r.QueryNoTracking<VariableSet>(v => v.Name == refusedName).AnyAsync())).ShouldBeFalse();
        (await VariableCountAsync(own.VariableSet)).ShouldBe(0);
    }

    [Fact]
    public async Task VariableSet_ScopedToAMissingId_IsRefusedTheSameWay()
    {
        await GivenSpacesAsync();

        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IVariableService>(s => s.CreateVariableSetAsync(CreateSet($"missing-{Guid.NewGuid():N}", Scoped("a", VariableScopeType.Environment, Missing)), CancellationToken.None)));

        refused.Message.ShouldBe(Refusal("Environment", Missing));
    }

    [Fact]
    public async Task VariableSet_ScopedToOwnSpaceResources_RolesAndNames_KeepsSaving()
    {
        var (own, _) = await GivenSpacesAsync();
        var scopes = Enum.GetValues<VariableScopeType>().Where(t => t != VariableScopeType.Role).Select(t => (t, ResourceOf(own, t).ToString())).Append((VariableScopeType.Role, "web")).Append((VariableScopeType.Environment, "Production")).ToArray();

        var created = await Run<IVariableService, VariableSetDto>(s => s.CreateVariableSetAsync(CreateSet($"ok-{Guid.NewGuid():N}", Scoped("a", scopes)), CancellationToken.None));
        await Run<IVariableService>(s => s.UpdateVariableSetAsync(UpdateSet(own.VariableSet, Scoped("a", scopes)), CancellationToken.None));

        (await StoredScopesAsync(created.Id)).ShouldBe(scopes, ignoreOrder: true);
        (await StoredScopesAsync(own.VariableSet)).ShouldBe(scopes, ignoreOrder: true);
    }

    [Fact]
    public async Task VariableSet_StoredWithAnotherSpacesScope_KeepsSaving_ButCannotAddAnother()
    {
        var (own, foreign) = await GivenSpacesAsync();
        var secondForeign = await SeedSpaceAsync(OtherSpaceId);

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var variable = new VariableEntity { VariableSetId = own.VariableSet, Name = "stored", Value = "v", Type = VariableType.String };
            await repository.InsertAsync(variable);
            await unitOfWork.SaveChangesAsync();
            await repository.InsertAsync(new VariableScope { VariableId = variable.Id, ScopeType = VariableScopeType.Environment, ScopeValue = foreign.Environment.ToString() });
            await unitOfWork.SaveChangesAsync();
        });

        await Run<IVariableService>(s => s.UpdateVariableSetAsync(UpdateSet(own.VariableSet, Scoped("stored", VariableScopeType.Environment, foreign.Environment), Scoped("renamed", VariableScopeType.Environment, own.Environment, foreign.Environment)), CancellationToken.None));
        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IVariableService>(s => s.UpdateVariableSetAsync(UpdateSet(own.VariableSet, Scoped("stored", VariableScopeType.Environment, foreign.Environment, secondForeign.Environment)), CancellationToken.None)));

        refused.Message.ShouldBe(Refusal("Environment", secondForeign.Environment));
        (await StoredScopesAsync(own.VariableSet)).Count(s => s == (VariableScopeType.Environment, foreign.Environment.ToString())).ShouldBe(2);
    }

    [Fact]
    public async Task AddVariables_IsCheckedAgainstTheSetsSpace()
    {
        var (own, foreign) = await GivenSpacesAsync();

        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IVariableService>(s => s.AddVariablesAsync(own.VariableSet, [Scoped("a", VariableScopeType.Channel, foreign.Channel)], CancellationToken.None)));
        await Run<IVariableService>(s => s.AddVariablesAsync(own.VariableSet, [Scoped("b", VariableScopeType.Channel, own.Channel)], CancellationToken.None));

        refused.Message.ShouldBe(Refusal("Channel", foreign.Channel));
        (await StoredScopesAsync(own.VariableSet)).ShouldBe([(VariableScopeType.Channel, own.Channel.ToString())]);
    }

    // Hundreds of variables cost one lookup per kind the save newly adds, and nothing when it only re-saves what is stored.
    [Fact]
    public async Task VariableSetSave_LooksEachKindUpOnce_HoweverManyVariables()
    {
        var (own, _) = await GivenSpacesAsync();
        var scopes = Enum.GetValues<VariableScopeType>().Where(t => t != VariableScopeType.Role).Select(t => (t, ResourceOf(own, t).ToString())).Append((VariableScopeType.Role, "web")).ToArray();
        var variables = Enumerable.Range(0, 300).Select(i => Scoped($"v{i}", scopes)).ToArray();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        var first = new SqlCapture();
        await Run<IVariableService>(s => s.UpdateVariableSetAsync(UpdateSet(own.VariableSet, variables), CancellationToken.None), first.Registration(connectionString));
        var again = new SqlCapture();
        await Run<IVariableService>(s => s.UpdateVariableSetAsync(UpdateSet(own.VariableSet, variables), CancellationToken.None), again.Registration(connectionString));

        ResolverCommands(first).ShouldBe(5, "one lookup per id kind (environment, machine, channel, action, process)");
        ResolverCommands(again).ShouldBe(0, "re-saving what is stored adds no reference to look up");
    }

    private static int ResolverCommands(SqlCapture capture) => capture.Commands.Count(sql => sql.Contains(ResourceScopeQueryTags.Resolver, StringComparison.Ordinal));

    // ── Steps ────────────────────────────────────────────────────────────────

    public enum StepField { Environments, ExcludedEnvironments, Channels }

    private static CreateOrUpdateDeploymentActionModel Action(StepField field, params int[] ids) => new()
    {
        Name = $"action-{Guid.NewGuid():N}",
        ActionType = "Squid.Script",
        Environments = field == StepField.Environments ? ids.ToList() : [],
        ExcludedEnvironments = field == StepField.ExcludedEnvironments ? ids.ToList() : [],
        Channels = field == StepField.Channels ? ids.ToList() : []
    };

    private static CreateOrUpdateDeploymentStepModel Step(string name, params CreateOrUpdateDeploymentActionModel[] actions) => new() { Name = name, StepType = "Action", Condition = "Success", StartTrigger = "StartAfterPrevious", PackageRequirement = "LetSquidDecide", Actions = actions.ToList() };

    private static int FieldResource(SpaceWorld world, StepField field) => field == StepField.Channels ? world.Channel : world.Environment;

    private static string FieldKind(StepField field) => field == StepField.Channels ? "Channel" : "Environment";

    private Task<int[]> StoredStepReferencesAsync(int stepId, StepField field) => Run<SquidDbContext, int[]>(db =>
    {
        var actions = db.Set<DeploymentAction>().Where(a => a.StepId == stepId).Select(a => a.Id);

        return field switch
        {
            StepField.Environments => db.Set<ActionEnvironment>().AsNoTracking().Where(e => actions.Contains(e.ActionId)).Select(e => e.EnvironmentId).ToArrayAsync(),
            StepField.ExcludedEnvironments => db.Set<ActionExcludedEnvironment>().AsNoTracking().Where(e => actions.Contains(e.ActionId)).Select(e => e.EnvironmentId).ToArrayAsync(),
            _ => db.Set<ActionChannel>().AsNoTracking().Where(c => actions.Contains(c.ActionId)).Select(c => c.ChannelId).ToArrayAsync()
        };
    });

    [Theory]
    [InlineData(StepField.Environments)]
    [InlineData(StepField.ExcludedEnvironments)]
    [InlineData(StepField.Channels)]
    public async Task Step_NamingAResourceOfAnotherSpace_IsRefusedOnCreateInsertAndUpdate_AndWritesNothing(StepField field)
    {
        var (own, foreign) = await GivenSpacesAsync();
        var refusedName = $"refused-{Guid.NewGuid():N}";
        var bad = Action(field, FieldResource(own, field), FieldResource(foreign, field));

        var refusedCreate = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IDeploymentStepService>(s => s.CreateDeploymentStepAsync(new CreateDeploymentStepCommand { ProcessId = own.Process, Step = Step(refusedName, bad) }, CancellationToken.None)));
        var refusedInsert = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IDeploymentStepService>(s => s.InsertDeploymentStepAsync(new CreateDeploymentStepCommand { ProcessId = own.Process, Step = Step(refusedName, bad) }, 1, CancellationToken.None)));
        var refusedUpdate = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IDeploymentStepService>(s => s.UpdateDeploymentStepAsync(new UpdateDeploymentStepCommand { Id = own.Step, Step = Step(refusedName, bad) }, CancellationToken.None)));
        var refusedAction = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IDeploymentStepService>(s => s.InsertActionAsync(own.Step, bad, 1, CancellationToken.None)));

        foreach (var refused in new[] { refusedCreate, refusedInsert, refusedUpdate, refusedAction }) refused.Message.ShouldBe(Refusal(FieldKind(field), FieldResource(foreign, field)));

        (await Run<IRepository, bool>(r => r.QueryNoTracking<DeploymentStep>(s => s.Name == refusedName).AnyAsync())).ShouldBeFalse();
        (await Run<IRepository, int>(r => r.QueryNoTracking<DeploymentStep>(s => s.Id == own.Step).Select(s => s.StepOrder).SingleAsync())).ShouldBe(1, "a refused insert must not open an order gap");
        (await Run<IRepository, int[]>(r => r.QueryNoTracking<DeploymentAction>(a => a.StepId == own.Step).Select(a => a.ActionOrder).ToArrayAsync())).ShouldBe([1], "a refused action insert must not open an order gap");
        (await StoredStepReferencesAsync(own.Step, field)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(StepField.Environments)]
    [InlineData(StepField.ExcludedEnvironments)]
    [InlineData(StepField.Channels)]
    public async Task Step_NamingOwnSpaceResources_KeepsSaving(StepField field)
    {
        var (own, _) = await GivenSpacesAsync();

        var created = await Run<IDeploymentStepService, int>(async s => (await s.CreateDeploymentStepAsync(new CreateDeploymentStepCommand { ProcessId = own.Process, Step = Step($"ok-{Guid.NewGuid():N}", Action(field, FieldResource(own, field))) }, CancellationToken.None)).Data.Id);
        await Run<IDeploymentStepService>(s => s.UpdateDeploymentStepAsync(new UpdateDeploymentStepCommand { Id = own.Step, Step = Step($"ok-{Guid.NewGuid():N}", Action(field, FieldResource(own, field))) }, CancellationToken.None));
        await Run<IDeploymentStepService>(s => s.InsertActionAsync(own.Step, Action(field, FieldResource(own, field)), 2, CancellationToken.None));

        (await StoredStepReferencesAsync(created, field)).ShouldBe([FieldResource(own, field)]);
        (await StoredStepReferencesAsync(own.Step, field)).ShouldBe([FieldResource(own, field), FieldResource(own, field)]);
    }

    [Fact]
    public async Task Step_StoredWithAnotherSpacesEnvironment_KeepsSaving_ButCannotAddAnother()
    {
        var (own, foreign) = await GivenSpacesAsync();
        var secondForeign = await SeedSpaceAsync(OtherSpaceId);

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(new ActionEnvironment { ActionId = own.Action, EnvironmentId = foreign.Environment });
            await unitOfWork.SaveChangesAsync();
        });

        await Run<IDeploymentStepService>(s => s.UpdateDeploymentStepAsync(new UpdateDeploymentStepCommand { Id = own.Step, Step = Step("kept", Action(StepField.Environments, own.Environment, foreign.Environment)) }, CancellationToken.None));
        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IDeploymentStepService>(s => s.UpdateDeploymentStepAsync(new UpdateDeploymentStepCommand { Id = own.Step, Step = Step("added", Action(StepField.Environments, foreign.Environment, secondForeign.Environment)) }, CancellationToken.None)));

        refused.Message.ShouldBe(Refusal("Environment", secondForeign.Environment));
        (await StoredStepReferencesAsync(own.Step, StepField.Environments)).ShouldBe([own.Environment, foreign.Environment], ignoreOrder: true);
    }
}
