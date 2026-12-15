using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.E2ETests.Infrastructure;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Enums;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Pipeline;

/// <summary>
/// Fidelity tier: MEDIUM-MOCK. The real <see cref="IDeploymentService"/> create gate (preview + validation), the real release snapshot and the real
/// <see cref="IDeploymentTaskExecutor"/> run against real Postgres; only the script execution strategy is the capturing fake (the run-on-server step needs
/// no target). Guards the Transient Deployment Targets policy being scoped to what the deployment needs: a process whose every step runs on the server
/// needs no targets, so an Unavailable machine in the environment must not refuse it, while a role-targeted step still is refused as before.
/// </summary>
[Trait("Category", "E2E")]
public class RunOnServerTransientTargetsE2ETests : IClassFixture<DeploymentPipelineFixture<RunOnServerTransientTargetsE2ETests>>
{
    private readonly DeploymentPipelineFixture<RunOnServerTransientTargetsE2ETests> _fixture;

    public RunOnServerTransientTargetsE2ETests(DeploymentPipelineFixture<RunOnServerTransientTargetsE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task AllStepsRunOnServer_UnavailableRoleTaggedTargets_DeploymentIsCreatedAndSucceeds()
    {
        _fixture.ExecutionCapture.Clear();

        var seed = await SeedAsync(stepRunsOnServer: true, stepTargetRoles: "web").ConfigureAwait(false);

        var taskId = await CreateDeploymentAsync(seed).ConfigureAwait(false);

        await _fixture.Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None)).ConfigureAwait(false);

        _fixture.ExecutionCapture.CapturedRequests.Count.ShouldBe(1);
        _fixture.ExecutionCapture.CapturedRequests[0].Machine.Name.ShouldBe("Squid Server");

        await AssertTaskStateAsync(taskId, TaskState.Success).ConfigureAwait(false);
    }

    [Fact]
    public async Task RoleTargetedStep_UnavailableTargetOfThatRole_StillRefusedByFailDeploymentPolicy()
    {
        var seed = await SeedAsync(stepRunsOnServer: false, stepTargetRoles: "web").ConfigureAwait(false);

        var ex = await Should.ThrowAsync<DeploymentValidationException>(() => CreateDeploymentAsync(seed)).ConfigureAwait(false);

        ex.Message.ShouldContain("unavailable", Case.Insensitive, "the 'Fail deployment' policy must still refuse a deployment whose role-targeted step has an unavailable target");
    }

    private async Task<int> CreateDeploymentAsync(SeedResult seed)
    {
        var releaseId = 0;
        var taskId = 0;

        await _fixture.Run<IReleaseService>(async releases =>
        {
            var created = await releases.CreateReleaseAsync(new CreateReleaseCommand { SpaceId = 1, ProjectId = seed.ProjectId, ChannelId = seed.ChannelId, Version = "1.0.0" }).ConfigureAwait(false);

            releaseId = created.Release.Id;
        }).ConfigureAwait(false);

        await _fixture.Run<IDeploymentService>(async deployments =>
        {
            var created = await deployments.CreateDeploymentAsync(new CreateDeploymentCommand { SpaceId = 1, ReleaseId = releaseId, EnvironmentId = seed.EnvironmentId, Name = $"E2E RunOnServer Unavail {Guid.NewGuid():N}"[..40] }).ConfigureAwait(false);

            taskId = created.TaskId;
        }).ConfigureAwait(false);

        return taskId;
    }

    private async Task<SeedResult> SeedAsync(bool stepRunsOnServer, string stepTargetRoles)
    {
        var seed = new SeedResult();

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);

            var variableSet = await builder.CreateVariableSetAsync().ConfigureAwait(false);
            var lifecycle = await builder.CreateLifecycleAsync($"E2E Transient Lifecycle {Guid.NewGuid():N}").ConfigureAwait(false);
            var projectGroup = await builder.CreateProjectGroupAsync($"E2E Transient Group {Guid.NewGuid():N}").ConfigureAwait(false);
            var process = await builder.CreateDeploymentProcessAsync().ConfigureAwait(false);
            var project = await builder.CreateProjectAsync(variableSet.Id, process.Id, projectGroup.Id, lifecycle.Id, $"E2E Transient Project {Guid.NewGuid():N}").ConfigureAwait(false);
            await builder.UpdateVariableSetOwnerAsync(variableSet, project.Id).ConfigureAwait(false);

            var step = await builder.CreateDeploymentStepAsync(process.Id, 1, "Only Step").ConfigureAwait(false);
            await builder.CreateStepPropertiesAsync(step.Id, ("Squid.Action.TargetRoles", stepTargetRoles)).ConfigureAwait(false);

            if (stepRunsOnServer)
                await builder.CreateStepPropertiesAsync(step.Id, ("Squid.Action.RunOnServer", "true")).ConfigureAwait(false);

            var action = await builder.CreateDeploymentActionAsync(step.Id, 1, "Script", actionType: "Squid.Script").ConfigureAwait(false);
            await builder.CreateActionPropertiesAsync(action.Id, ("Squid.Action.Script.ScriptBody", "echo 'server-script'"), ("Squid.Action.Script.Syntax", "Bash")).ConfigureAwait(false);

            var channel = await builder.CreateChannelAsync(project.Id, lifecycle.Id).ConfigureAwait(false);
            var environment = await builder.CreateEnvironmentAsync($"E2E Transient Env {Guid.NewGuid():N}"[..40]).ConfigureAwait(false);
            await builder.CreateLifecyclePhaseAsync(lifecycle.Id, environment.Id).ConfigureAwait(false);

            // Default project settings: Transient Deployment Targets = 'Fail deployment'. Two role-tagged machines, both Unavailable.
            foreach (var role in new[] { "web", "api" })
            {
                var machine = await builder.CreateMachineAsync(environment.Id, $"e2e-transient-{role}-{Guid.NewGuid():N}"[..30], role).ConfigureAwait(false);

                machine.HealthStatus = MachineHealthStatus.Unavailable;
                await repository.UpdateAsync(machine).ConfigureAwait(false);
            }

            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

            seed.ProjectId = project.Id;
            seed.ChannelId = channel.Id;
            seed.EnvironmentId = environment.Id;
        }).ConfigureAwait(false);

        return seed;
    }

    private async Task AssertTaskStateAsync(int taskId, string expectedState)
    {
        await _fixture.Run<IServerTaskDataProvider>(async taskDataProvider =>
        {
            var task = await taskDataProvider.GetServerTaskByIdAsync(taskId, CancellationToken.None).ConfigureAwait(false);

            task.State.ShouldBe(expectedState);
        }).ConfigureAwait(false);
    }

    private sealed class SeedResult
    {
        public int ProjectId { get; set; }
        public int ChannelId { get; set; }
        public int EnvironmentId { get; set; }
    }
}
