using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.DeploymentCompletions;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Security;
using Squid.Message.Commands.Deployments.Release;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.UnitTests.Services.Deployments.Release;

public class ReleaseServiceDeleteReleaseTests
{
    private readonly Mock<IReleaseDataProvider> _releaseDataProvider = new();
    private readonly Mock<IRepository> _repository = new();

    private ReleaseService CreateSut() => new(
        Mock.Of<IMapper>(),
        _releaseDataProvider.Object,
        Mock.Of<IReleaseSelectedPackageDataProvider>(),
        Mock.Of<IDeploymentCompletionDataProvider>(),
        Mock.Of<IDeploymentSnapshotService>(),
        new SensitiveVariableHandler(),
        Mock.Of<IChannelVersionRuleDataProvider>(),
        Mock.Of<IChannelVersionRuleValidator>(),
        Mock.Of<ILifecycleResolver>(),
        Mock.Of<ILifecycleProgressionEvaluator>(),
        Mock.Of<ILifeCycleDataProvider>(),
        Mock.Of<IEnvironmentDataProvider>(),
        _repository.Object,
        Mock.Of<IResourceScopeFilter>(),
        Mock.Of<IReleaseDraftResolver>(),
        Mock.Of<ICallerOriginAccessor>(),
        Mock.Of<IAgentCallContext>(),
        Mock.Of<Squid.Core.Services.Publishing.PublicValueChecks.IReleasePublicValues>(),
        Mock.Of<Squid.Core.Services.Events.IDocumentChangeAnnotator>(),
        Mock.Of<IReleaseDeploymentAccess>());

    [Fact]
    public async Task DeleteReleaseAsync_ReleaseHasDeployments_RefusesWithoutDeletingAnything()
    {
        _releaseDataProvider.Setup(p => p.GetReleaseByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseEntity { Id = 7 });
        _repository.Setup(r => r.AnyAsync<Deployment>(It.IsAny<Expression<Func<Deployment, bool>>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var error = await Should.ThrowAsync<ReleaseHasDeploymentsException>(() => CreateSut().DeleteReleaseAsync(new DeleteReleaseCommand { ReleaseId = 7 }));

        error.ReleaseId.ShouldBe(7);
        error.Message.ShouldContain("cannot be deleted manually");
        error.Message.ShouldNotContain("Remove its deployment history");
        _repository.Verify(r => r.ExecuteDeleteAsync<ReleaseSelectedPackage>(It.IsAny<Expression<Func<ReleaseSelectedPackage, bool>>>(), It.IsAny<CancellationToken>()), Times.Never);
        _releaseDataProvider.Verify(p => p.DeleteReleaseAsync(It.IsAny<ReleaseEntity>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteReleaseAsync_MissingRelease_AnswersNotFound()
    {
        _releaseDataProvider.Setup(p => p.GetReleaseByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync((ReleaseEntity)null);

        await Should.ThrowAsync<ReleaseNotFoundException>(() => CreateSut().DeleteReleaseAsync(new DeleteReleaseCommand { ReleaseId = 7 }));

        _repository.Verify(r => r.AnyAsync<Deployment>(It.IsAny<Expression<Func<Deployment, bool>>>(), It.IsAny<CancellationToken>()), Times.Never);
        _releaseDataProvider.Verify(p => p.DeleteReleaseAsync(It.IsAny<ReleaseEntity>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
