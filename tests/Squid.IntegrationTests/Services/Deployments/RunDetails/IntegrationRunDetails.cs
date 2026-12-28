using Autofac;
using Microsoft.EntityFrameworkCore;
using Moq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Security;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Deployments.Interruption;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Requests.Deployments.Interruption;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Deployments.RunDetails;

/// <summary>
/// Fidelity: HIGH. Real Postgres, the real release service, the real deployment service (preview and create), the real executor with a manual
/// intervention step and a run-on-server Bash step, the real interruption service and the real task wait. What an agent learns about a run: the
/// prompted variables a deployment needs (saved through the variable service, so they survive its save and read, and carried by the release's
/// snapshot), sensitive ones stored encrypted and read back decrypted; that only a deployment an AI agent created is refused without a required
/// value (any other runs on as before); and what an interruption asks of whom. Each step's status on real Postgres is in
/// <c>IntegrationServerTaskProgressWait</c>; the run's own activity tree and log are followed over MCP in <c>McpRunDetailsE2ETests</c>.
/// </summary>
public class IntegrationRunDetails : IntegrationTestBase<IntegrationRunDetails>
{
    private const string Secret = "run-details-s3cret-value";
    private const string Instructions = "Check the smoke dashboard, then proceed";

    public IntegrationRunDetails() : base("RunDetails", "squid_it_run_details")
    {
    }

    private sealed record World(int ReleaseId, int EnvironmentId, int TeamId, string TeamName, int ProjectId, int VariableSetId, int OtherEnvironmentId);

    [Fact]
    public async Task ThePreview_DescribesThePromptedVariables_WithoutChangingWhetherItCanDeploy()
    {
        var world = await SeedAsync();

        var bare = await PreviewAsync(new CreateDeploymentCommand { ReleaseId = world.ReleaseId, EnvironmentId = world.EnvironmentId });
        var answered = await PreviewAsync(new CreateDeploymentCommand { ReleaseId = world.ReleaseId, EnvironmentId = world.EnvironmentId, FormValues = new() { ["Region"] = "eu" }, SensitiveFormValues = new() { ["Db.Password"] = Secret } });

        bare.CanDeploy.ShouldBe(answered.CanDeploy, "a missing prompt is only described: the preview the UI reads, and a direct create, behave as before");
        bare.BlockingReasons.ShouldBe(answered.BlockingReasons);
        bare.PromptedVariables.Select(p => (p.Name, p.IsSensitive, p.IsMissing)).ShouldBe([("Db.Password", true, true), ("Region", false, true), ("Note", false, false)], ignoreOrder: true);
        answered.PromptedVariables.ShouldAllBe(p => !p.IsMissing);
        answered.PromptedVariables.Where(p => p.Name != "Note").ShouldAllBe(p => p.IsProvided);
    }

    // The preview a person's client asks for binds the query string: it never takes a sensitive value, so none is ever put in a URL for it.
    [Fact]
    public async Task APersonsPreview_IgnoresSensitiveValues_AndTheServersFlag()
    {
        var world = await SeedAsync();

        var preview = await Run<IDeploymentService, DeploymentPreviewResult>(s => s.PreviewDeploymentAsync(new DeploymentRequestPayload { ReleaseId = world.ReleaseId, EnvironmentId = world.EnvironmentId, SensitiveFormValues = new() { ["Db.Password"] = Secret }, EnforcePrompts = true }));

        preview.PromptedVariables.Single(p => p.Name == "Db.Password").IsProvided.ShouldBeFalse();
    }

    [Fact]
    public async Task ARealRun_StoresTheSensitivePromptEncrypted_PausesOnTheIntervention_AndTellsWhatItAsksOfWhom()
    {
        var world = await SeedAsync();

        var taskId = await CreateAndRunAsync(world);

        await AssertStoredEncryptedAsync(taskId);

        var paused = await WaitAsync(taskId);

        (paused.State, paused.HasPendingInterruptions).ShouldBe((TaskState.Paused, true));

        var interruption = (await ListInterruptionsAsync(taskId)).Items.ShouldHaveSingleItem();

        interruption.Instructions.ShouldBe(Instructions);
        interruption.Options.ShouldBe(["Proceed", "Abort"]);
        interruption.ResponsibleTeams.Select(t => (t.Id, t.Name)).ShouldBe([(world.TeamId, world.TeamName)]);
        interruption.CreatedDate.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-5));

        await ProceedAndResumeAsync(taskId, interruption.Id);

        (await WaitAsync(taskId)).State.ShouldBe(TaskState.Success, "the run decrypted the sensitive prompt, so the required prompt was answered");
    }

    // A variable's prompt survives the store's save and read (it used to be dropped on both, so no release ever carried one).
    [Fact]
    public async Task APrompt_SurvivesTheVariableStoresSaveAndRead()
    {
        var world = await SeedAsync();

        var read = await Run<IVariableService, VariableSetDto>(variables => variables.GetVariableSetByIdAsync(world.VariableSetId, CancellationToken.None));

        read.Variables.Select(v => (v.Name, v.PromptLabel, v.PromptDescription, v.PromptRequired)).ShouldBe([("Db.Password", "Database password", "Database password, asked at deploy", true), ("Region", "Region", "Region, asked at deploy", true), ("Note", "Note", "Note, asked at deploy", true), ("Elsewhere", "Elsewhere", "Elsewhere, asked at deploy", true)], ignoreOrder: true);
    }

    // What the UI sends (no prompt values): the run goes on as it always did, the missing prompt only logged; the stored request says nothing new.
    [Fact]
    public async Task ADeploymentAPersonCreated_WithoutThePromptValues_RunsOnAsBefore()
    {
        var world = await SeedAsync();

        var taskId = await CreateAndRunAsync(world, new CreateDeploymentCommand { SpaceId = 1, ReleaseId = world.ReleaseId, EnvironmentId = world.EnvironmentId });

        (await WaitAsync(taskId)).State.ShouldBe(TaskState.Paused, "it passed the prompt check and reached the manual intervention");
        (await StoredJsonAsync(taskId)).ShouldNotContain("EnforcePrompts");
    }

    // An AI agent's deployment that reached the run without its required values (a plan blocks it first) is refused before any step runs.
    [Fact]
    public async Task ADeploymentAnAgentCreated_WithoutThePromptValues_IsRefusedByTheRun()
    {
        var world = await SeedAsync();

        var taskId = await CreateAsync(new CreateDeploymentCommand { SpaceId = 1, ReleaseId = world.ReleaseId, EnvironmentId = world.EnvironmentId }, AsAiAgent);

        var refused = await Should.ThrowAsync<DeploymentValidationException>(() => Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None)));

        refused.Message.ShouldContain("(Db.Password) has no value provided");
        (await WaitAsync(taskId)).State.ShouldBe(TaskState.Failed);
        (await StoredJsonAsync(taskId)).ShouldContain("\"EnforcePrompts\":true");
        (await InterruptionCountAsync(taskId)).ShouldBe(0, "no step ran");
    }

    // A deployment that another operation creates in turn (a rollback, a publish) is not the agent's own call: its run keeps the old warning.
    [Fact]
    public async Task ADeploymentCreatedInsideAnAgentsOtherCall_IsNotRefusedForPrompts()
    {
        var world = await SeedAsync();
        var taskId = 0;

        await Run<IAgentCallContext, IDeploymentService>(async (calls, deployments) =>
        {
            calls.Enter(new CreateReleaseCommand());

            taskId = (await deployments.CreateDeploymentAsync(new CreateDeploymentCommand { SpaceId = 1, ReleaseId = world.ReleaseId, EnvironmentId = world.EnvironmentId })).TaskId;
        }, AsAiAgent);

        (await StoredJsonAsync(taskId)).ShouldNotContain("EnforcePrompts");
    }

    // ── Steps ───────────────────────────────────────────────────────────────

    private Task<DeploymentPreviewResult> PreviewAsync(CreateDeploymentCommand command) => Run<IDeploymentService, DeploymentPreviewResult>(s => s.PreviewCreateDeploymentAsync(command));

    private Task<int> CreateAndRunAsync(World world) => CreateAndRunAsync(world, new CreateDeploymentCommand { SpaceId = 1, ReleaseId = world.ReleaseId, EnvironmentId = world.EnvironmentId, FormValues = new() { ["Region"] = "eu" }, SensitiveFormValues = new() { ["Db.Password"] = Secret } });

    private async Task<int> CreateAndRunAsync(World world, CreateDeploymentCommand command)
    {
        var taskId = await CreateAsync(command);

        await Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None));

        return taskId;
    }

    private async Task<int> CreateAsync(CreateDeploymentCommand command, Action<ContainerBuilder> caller = null)
    {
        var taskId = 0;

        await Run<IDeploymentService>(async deployments =>
        {
            var created = await deployments.CreateDeploymentAsync(command);

            created.Deployment.Json.ShouldNotContain(Secret, customMessage: "every deployment read answers this JSON");
            taskId = created.TaskId;
        }, caller);

        return taskId;
    }

    // The deployment is created as an AI agent's call (the origin the gate records); its run is the server's own, as always.
    private static void AsAiAgent(ContainerBuilder builder)
    {
        var origin = new Mock<ICallerOriginAccessor>();

        origin.SetupGet(o => o.IsAiAgent).Returns(true);
        builder.RegisterInstance(origin.Object).As<ICallerOriginAccessor>();
    }

    private Task<string> StoredJsonAsync(int taskId) => Run<SquidDbContext, string>(db => db.Set<Deployment>().AsNoTracking().Where(d => d.TaskId == taskId).Select(d => d.Json).SingleAsync());

    private Task<int> InterruptionCountAsync(int taskId) => Run<SquidDbContext, int>(db => db.Set<DeploymentInterruption>().CountAsync(i => i.ServerTaskId == taskId));

    private Task AssertStoredEncryptedAsync(int taskId) => Run<SquidDbContext, IAtRestSecretProtector>(async (db, protector) =>
    {
        var deployment = await db.Set<Deployment>().AsNoTracking().SingleAsync(d => d.TaskId == taskId);
        var payload = System.Text.Json.JsonSerializer.Deserialize<DeploymentRequestPayload>(deployment.Json);

        deployment.Json.ShouldNotContain(Secret);
        payload.SensitiveFormValues["Db.Password"].ShouldNotBe(Secret);
        PromptedFormValues.Unprotected(payload, protector)["Db.Password"].ShouldBe(Secret);
    });

    private Task<ServerTaskProgressUpdateDto> WaitAsync(int taskId) => Run<IServerTaskProgressWaiter, ServerTaskProgressUpdateDto>(w => w.WaitAsync(new WaitServerTaskProgressRequest { TaskId = taskId, WaitSeconds = 1 }));

    private Task<PagedResult<InterruptionDto>> ListInterruptionsAsync(int taskId) => Run<IDeploymentInterruptionService, PagedResult<InterruptionDto>>(s => s.ListPendingInterruptionsAsync(new ListTaskInterruptionsRequest { SpaceId = 1, TaskId = taskId }));

    // What the submit handler does: answer it, then resume the task; the fixture has no Hangfire server, so the resumed run is started here.
    private async Task ProceedAndResumeAsync(int taskId, int interruptionId)
    {
        await Run<IDeploymentInterruptionService, IServerTaskControlService>(async (interruptions, control) =>
        {
            await interruptions.SubmitInterruptionAsync(interruptionId, new Dictionary<string, string> { ["Result"] = "Proceed" });
            await control.TryAutoResumeAsync(taskId);
        });

        await Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None, resume: true));
    }

    // ── Seeding ─────────────────────────────────────────────────────────────

    // A release prompting for a sensitive required value, a required plain one and a required one with a default; a manual intervention a team
    // the current user belongs to answers, then a run-on-server Bash step that reads both answers.
    private async Task<World> SeedAsync()
    {
        World world = null;
        var suffix = Guid.NewGuid().ToString("N")[..8];

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var environment = await builder.CreateEnvironmentAsync($"Run details {suffix}");
            var lifecycle = await builder.CreateLifecycleAsync($"Run details {suffix}");

            await builder.CreateLifecyclePhaseAsync(lifecycle.Id, environment.Id);

            var variableSet = await builder.CreateVariableSetAsync();
            var process = await builder.CreateDeploymentProcessAsync();
            var project = await builder.CreateProjectAsync(variableSet.Id, process.Id, 1, lifecycle.Id, $"Run details {suffix}");

            await builder.UpdateVariableSetOwnerAsync(variableSet, project.Id);

            var team = new Team { Name = $"Release approvers {suffix}", SpaceId = 1 };

            await repository.InsertAsync(team);
            await unitOfWork.SaveChangesAsync();
            await repository.InsertAsync(new TeamMember { TeamId = team.Id, UserId = CurrentUsers.InternalUser.Id });
            await unitOfWork.SaveChangesAsync();

            await AddStepsAsync(builder, process.Id, team.Id);

            var other = await builder.CreateEnvironmentAsync($"Elsewhere {suffix}");

            world = new World(0, environment.Id, team.Id, team.Name, project.Id, variableSet.Id, other.Id);
        });

        await AddPromptsAsync(world.VariableSetId, world.OtherEnvironmentId);

        return world with { ReleaseId = await CreateReleaseAsync(world) };
    }

    private static async Task AddStepsAsync(TestDataBuilder builder, int processId, int teamId)
    {
        var approve = await builder.CreateDeploymentStepAsync(processId, 1, "Approve");
        var approveAction = await builder.CreateDeploymentActionAsync(approve.Id, 1, "Approve", actionType: SpecialVariables.ActionTypes.Manual);

        await builder.CreateActionPropertiesAsync(approveAction.Id, (SpecialVariables.Action.ManualInstructions, Instructions), (SpecialVariables.Action.ManualResponsibleTeamIds, teamId.ToString()));

        var script = await builder.CreateDeploymentStepAsync(processId, 2, "Say");

        await builder.CreateStepPropertiesAsync(script.Id, ("Squid.Action.RunOnServer", "true"));

        var scriptAction = await builder.CreateDeploymentActionAsync(script.Id, 1, "Say", actionType: SpecialVariables.ActionTypes.Script);

        await builder.CreateActionPropertiesAsync(scriptAction.Id, ("Squid.Action.Script.ScriptBody", "echo \"region=#{Region}\"; p='#{Db.Password}'; echo \"password-length=${#p}\""), ("Squid.Action.Script.Syntax", "Bash"));
    }

    private async Task<int> CreateReleaseAsync(World world)
    {
        var releaseId = 0;

        await Run<SquidDbContext, IReleaseService>(async (db, releases) =>
        {
            var channel = await db.Set<Channel>().AsNoTracking().FirstAsync(c => c.ProjectId == world.ProjectId);
            var created = await releases.CreateReleaseAsync(new CreateReleaseCommand { SpaceId = 1, ProjectId = world.ProjectId, ChannelId = channel.Id, Version = "1.0.0" });

            releaseId = created.Release.Id;
        });

        return releaseId;
    }

    // Saved as a person saves them: through the variable service, which encrypts a sensitive value on save and decrypts it on read.
    // A fourth prompt is scoped to another environment: it is not this deployment's, so neither the preview nor the run asks for it.
    private Task AddPromptsAsync(int variableSetId, int otherEnvironmentId) => Run<IVariableService>(variables => variables.AddVariablesAsync(variableSetId, [Prompt("Db.Password", "Database password", true, string.Empty), Prompt("Region", "Region", false, string.Empty), Prompt("Note", "Note", false, "default note"), ScopedTo(Prompt("Elsewhere", "Elsewhere", false, string.Empty), otherEnvironmentId)], CancellationToken.None));

    private static VariableModel ScopedTo(VariableModel variable, int environmentId)
    {
        variable.Scopes = [new VariableScopeModel { ScopeType = VariableScopeType.Environment, ScopeValue = environmentId.ToString() }];

        return variable;
    }

    private static VariableModel Prompt(string name, string label, bool sensitive, string value) => new() { Name = name, Value = value, Type = sensitive ? VariableType.Password : VariableType.String, IsSensitive = sensitive, PromptLabel = label, PromptDescription = $"{label}, asked at deploy", PromptRequired = true };
}
