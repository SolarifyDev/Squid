using Squid.Core.Persistence.Db;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Deployments.Variables;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Requests.Deployments.Release;

namespace Squid.IntegrationTests.Deployments.Releases;

/// <summary>Reading a release's variable snapshot masks sensitive values, while a deployment of the same release still gets the real ones.</summary>
public class IntegrationReleaseVariableSnapshot : IntegrationTestBase<IntegrationReleaseVariableSnapshot>
{
    private const string SecretValue = "s3cret-of-the-release";

    public IntegrationReleaseVariableSnapshot()
        : base("ReleaseVariableSnapshot", "squid_it_release_variable_snapshot")
    {
    }

    [Fact]
    public async Task Read_MasksSensitiveValues_AndADeploymentStillGetsThem()
    {
        var (releaseId, deploymentId) = await SeedDeployedReleaseAsync().ConfigureAwait(false);

        var read = await Run<IReleaseService, GetReleaseVariableSnapshotResponse>(service => service.GetReleaseVariableSnapshotAsync(new GetReleaseVariableSnapshotRequest { ReleaseId = releaseId })).ConfigureAwait(false);
        var deployed = await Run<IDeploymentVariableResolver, List<Squid.Message.Models.Deployments.Variable.VariableDto>>(resolver => resolver.ResolveVariablesAsync(deploymentId, CancellationToken.None)).ConfigureAwait(false);

        var shown = read.Data.VariableSnapshot.Data.Variables;

        shown.Single(v => v.Name == "Password").Value.ShouldBe(MaskedSensitiveValues.Mask);
        shown.Single(v => v.Name == "Password").IsSensitive.ShouldBeTrue();
        shown.Single(v => v.Name == "LogLevel").Value.ShouldBe("info");
        deployed.Single(v => v.Name == "Password").Value.ShouldBe(SecretValue, "a deployment runs with the value itself, never the mask");
    }

    private async Task<(int ReleaseId, int DeploymentId)> SeedDeployedReleaseAsync()
    {
        var ids = (ReleaseId: 0, DeploymentId: 0);

        await Run<IRepository, IUnitOfWork, IVariableDataProvider, IDeploymentSnapshotService>(async (repository, unitOfWork, variables, snapshots) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var set = await builder.CreateVariableSetAsync().ConfigureAwait(false);

            await variables.AddVariablesAsync(set.Id, [Variable(set.Id, "Password", SecretValue, true), Variable(set.Id, "LogLevel", "info", false)]).ConfigureAwait(false);

            var snapshot = await snapshots.SnapshotVariableSetFromIdsAsync([set.Id]).ConfigureAwait(false);
            var project = await builder.CreateProjectAsync(set.Id).ConfigureAwait(false);
            var channel = await builder.CreateChannelAsync(project.Id).ConfigureAwait(false);
            var environment = await builder.CreateEnvironmentAsync().ConfigureAwait(false);
            var release = await builder.CreateReleaseAsync(project.Id, channel.Id).ConfigureAwait(false);
            var task = await builder.CreateServerTaskAsync("Success").ConfigureAwait(false);
            var deployment = await builder.CreateDeploymentAsync(project.Id, environment.Id, release.Id, task.Id, channel.Id).ConfigureAwait(false);

            release.ProjectVariableSetSnapshotId = snapshot.Id;
            deployment.VariableSetSnapshotId = snapshot.Id;

            await repository.UpdateAsync(release).ConfigureAwait(false);
            await repository.UpdateAsync(deployment).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

            ids = (release.Id, deployment.Id);
        }).ConfigureAwait(false);

        return ids;
    }

    private static Squid.Core.Persistence.Entities.Deployments.Variable Variable(int setId, string name, string value, bool isSensitive) => new()
    {
        VariableSetId = setId,
        Name = name,
        Value = value,
        Description = string.Empty,
        Type = VariableType.String,
        IsSensitive = isSensitive,
        LastModifiedDate = DateTimeOffset.UtcNow
    };
}
