using Squid.Core.Persistence.Db;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.DeploymentCompletions;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Security;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Requests.Deployments.Release;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.UnitTests.Services.Deployments.ReleaseServices;

public class ReleaseVariableSnapshotTests
{
    private readonly Mock<IReleaseDataProvider> _releases = new();
    private readonly Mock<IDeploymentSnapshotService> _snapshots = new();

    [Theory]
    [InlineData(true, "s3cret", MaskedSensitiveValues.Mask)]
    [InlineData(true, "", MaskedSensitiveValues.Mask)]
    [InlineData(true, null, MaskedSensitiveValues.Mask)]
    [InlineData(false, "info", "info")]
    [InlineData(false, "", "")]
    [InlineData(false, null, null)]
    public async Task Read_MasksOnlySensitiveValues(bool isSensitive, string stored, string shown)
    {
        var scopes = new List<VariableScopeDto> { new() };
        SetUpSnapshot(new VariableDto { Id = 3, VariableSetId = 5, Name = "Setting", Value = stored, IsSensitive = isSensitive, Scopes = scopes });

        var response = await CreateSut().GetReleaseVariableSnapshotAsync(new GetReleaseVariableSnapshotRequest { ReleaseId = 1 });

        var variable = response.Data.VariableSnapshot.Data.Variables.ShouldHaveSingleItem();
        variable.Value.ShouldBe(shown);
        variable.Id.ShouldBe(3);
        variable.VariableSetId.ShouldBe(5);
        variable.Name.ShouldBe("Setting");
        variable.IsSensitive.ShouldBe(isSensitive);
        variable.Scopes.ShouldBe(scopes);
    }

    [Fact]
    public async Task Read_UnknownRelease_ThrowsReleaseNotFound()
    {
        await Should.ThrowAsync<ReleaseNotFoundException>(() => CreateSut().GetReleaseVariableSnapshotAsync(new GetReleaseVariableSnapshotRequest { ReleaseId = 404 }));
    }

    private void SetUpSnapshot(params VariableDto[] variables)
    {
        _releases.Setup(x => x.GetReleaseByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseEntity { Id = 1, ProjectVariableSetSnapshotId = 9 });
        _snapshots.Setup(x => x.LoadVariableSetSnapshotAsync(9, It.IsAny<CancellationToken>())).ReturnsAsync(new VariableSetSnapshotDto { Id = 9, Data = new VariableSetSnapshotDataDto { Variables = [.. variables] } });
    }

    private ReleaseService CreateSut() => new(
        Mock.Of<IMapper>(),
        _releases.Object,
        Mock.Of<IReleaseSelectedPackageDataProvider>(),
        Mock.Of<IDeploymentCompletionDataProvider>(),
        _snapshots.Object,
        new SensitiveVariableHandler(),
        Mock.Of<IChannelVersionRuleDataProvider>(),
        Mock.Of<IChannelVersionRuleValidator>(),
        Mock.Of<ILifecycleResolver>(),
        Mock.Of<ILifecycleProgressionEvaluator>(),
        Mock.Of<ILifeCycleDataProvider>(),
        Mock.Of<IEnvironmentDataProvider>(),
        Mock.Of<IRepository>(),
        Mock.Of<IResourceScopeFilter>(),
        Mock.Of<IReleaseDraftResolver>(),
        Mock.Of<ICallerOriginAccessor>(),
        Mock.Of<IAgentCallContext>(),
        Mock.Of<Squid.Core.Services.Publishing.PublicValueChecks.IReleasePublicValues>(),
        Mock.Of<Squid.Core.Services.Events.IDocumentChangeAnnotator>(),
        Mock.Of<IReleaseDeploymentAccess>());
}
