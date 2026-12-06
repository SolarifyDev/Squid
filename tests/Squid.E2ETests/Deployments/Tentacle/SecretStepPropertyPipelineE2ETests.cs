using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Deployments.Process.Action;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.E2ETests.Infrastructure;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Tentacle;

/// <summary>
/// High fidelity on the server side: the real deployment pipeline (snapshot, prepare, variable expansion, the IIS handler, renderer) runs an IIS
/// step whose application pool password is stored encrypted through the production data provider, or as a plain row from before; only the
/// execution strategy is swapped for <see cref="CapturingExecutionStrategy"/> (no Windows host). The script the agent would run carries the
/// password in clear, the snapshot never does, and the variable the agent receives for it is sensitive, so every log masker hides it.
/// </summary>
[Trait("Category", "E2E")]
public class SecretStepPropertyPipelineE2ETests : IClassFixture<DeploymentPipelineFixture<SecretStepPropertyPipelineE2ETests>>
{
    private const string Pool = "Squid.Action.IISWebSite.ApplicationPoolPassword";

    private readonly DeploymentPipelineFixture<SecretStepPropertyPipelineE2ETests> _fixture;

    public SecretStepPropertyPipelineE2ETests(DeploymentPipelineFixture<SecretStepPropertyPipelineE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeployment_RunsTheStoredSecret_InClear_StoredEncryptedOrPlainFromBefore(bool savedEncrypted)
    {
        _fixture.ExecutionCapture.Clear();

        var password = $"Pool'Pw-{Guid.NewGuid():N}";
        var (serverTaskId, actionId) = await SeedAsync(password, savedEncrypted);

        var stored = await StoredAsync(actionId);

        (savedEncrypted ? stored.StartsWith("SQUID_ENCRYPTED") : stored == password).ShouldBeTrue("saved through the data provider it is an envelope; a row from before is plain");

        await _fixture.Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(serverTaskId, CancellationToken.None));

        var captured = _fixture.ExecutionCapture.CapturedRequests.ShouldHaveSingleItem();

        captured.ScriptBody.ShouldContain($"$SquidParameters['{Pool}'] = 'Pool''Pw-", customMessage: "the IIS script gets the password itself, escaped for PowerShell, never the envelope");
        captured.ScriptBody.ShouldContain(password.Replace("'", "''"));
        captured.ScriptBody.ShouldNotContain("SQUID_ENCRYPTED");
        (captured.Variables ?? []).Where(v => v.Name == Pool).ShouldAllBe(v => v.IsSensitive && v.Value == password);
        (await TaskStateAsync(serverTaskId)).ShouldBe(TaskState.Success);
    }

    private async Task<(int ServerTaskId, int ActionId)> SeedAsync(string password, bool savedEncrypted)
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var ids = (0, 0);

        await _fixture.Run<IRepository, IUnitOfWork, IDeploymentActionPropertyDataProvider>(async (repository, unitOfWork, properties) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var variableSet = await builder.CreateVariableSetAsync();
            var project = await builder.CreateProjectAsync(variableSet.Id);
            await builder.UpdateVariableSetOwnerAsync(variableSet, project.Id);

            var process = await builder.CreateDeploymentProcessAsync();
            await builder.UpdateProjectProcessIdAsync(project, process.Id);

            var step = await builder.CreateDeploymentStepAsync(process.Id, 1, "Deploy to IIS");
            await builder.CreateStepPropertiesAsync(step.Id, ("Squid.Action.TargetRoles", "iis-secret"));

            var action = await builder.CreateDeploymentActionAsync(step.Id, 1, "IIS WebSite", actionType: "Squid.DeployToIISWebSite");
            await builder.CreateActionMachineRolesAsync(action.Id, "iis-secret");

            (string, string)[] values = [("Squid.Action.IISWebSite.CreateOrUpdateWebSite", "True"), ("Squid.Action.IISWebSite.WebSiteName", "Orders"), ("Squid.Action.IISWebSite.ApplicationPoolName", "Orders"), ("Squid.Action.IISWebSite.ApplicationPoolIdentityType", "SpecificUser"), ("Squid.Action.IISWebSite.ApplicationPoolUsername", @".\orders"), (Pool, password)];

            if (savedEncrypted) await properties.AddDeploymentActionPropertiesAsync(values.Select(v => new DeploymentActionProperty { ActionId = action.Id, PropertyName = v.Item1, PropertyValue = v.Item2 }).ToList());
            else await builder.CreateActionPropertiesAsync(action.Id, values);

            var channel = await builder.CreateChannelAsync(project.Id, project.LifecycleId);
            var environment = await builder.CreateEnvironmentAsync($"E2E IIS Secret Env {suffix}");

            await repository.InsertAsync(new Machine { Name = $"E2E IIS Secret Target {suffix}", Roles = DeploymentTargetFinder.SerializeRoles(["iis-secret"]), EnvironmentIds = DeploymentTargetFinder.SerializeIds([environment.Id]), Endpoint = JsonSerializer.Serialize(new { CommunicationStyle = "TentaclePolling", SubscriptionId = $"sub-{suffix}", Thumbprint = $"E2E-IIS-SECRET-{suffix}" }), SpaceId = 1, Slug = $"e2e-iis-secret-{suffix}" });
            await unitOfWork.SaveChangesAsync();

            var release = await builder.CreateReleaseAsync(project.Id, channel.Id, "1.0.0");
            var deployment = new Deployment { Name = $"E2E IIS Secret {suffix}", SpaceId = 1, ChannelId = channel.Id, ProjectId = project.Id, ReleaseId = release.Id, EnvironmentId = environment.Id, DeployedBy = 1, CreatedDate = DateTimeOffset.UtcNow, Json = string.Empty };

            await repository.InsertAsync(deployment);
            await unitOfWork.SaveChangesAsync();

            var task = new ServerTask { Name = $"E2E IIS Secret Task {suffix}", Description = "E2E IIS secret", QueueTime = DateTimeOffset.UtcNow, State = TaskState.Pending, ServerTaskType = "Deploy", ProjectId = project.Id, EnvironmentId = environment.Id, SpaceId = 1, LastModifiedDate = DateTimeOffset.UtcNow, BusinessProcessState = "Queued", StateOrder = 1, Weight = 1, JSON = string.Empty, ServerNodeId = Guid.NewGuid(), DataVersion = [] };

            await repository.InsertAsync(task);
            await unitOfWork.SaveChangesAsync();

            deployment.TaskId = task.Id;
            await repository.UpdateAsync(deployment);
            await unitOfWork.SaveChangesAsync();

            ids = (task.Id, action.Id);
        });

        return ids;
    }

    private async Task<string> StoredAsync(int actionId)
    {
        string value = null;

        await _fixture.Run<IRepository>(async repository => value = await repository.QueryNoTracking<DeploymentActionProperty>(p => p.ActionId == actionId && p.PropertyName == Pool).Select(p => p.PropertyValue).SingleAsync());

        return value;
    }

    private async Task<string> TaskStateAsync(int serverTaskId)
    {
        string state = null;

        await _fixture.Run<IServerTaskDataProvider>(async tasks => state = (await tasks.GetAllServerTasksAsync(CancellationToken.None)).Single(t => t.Id == serverTaskId).State);

        return state;
    }
}
