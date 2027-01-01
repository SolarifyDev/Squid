using System.Collections.Generic;
using System.Linq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Deployments.DeploymentCompletions;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Security;
using Squid.Message.Commands.Deployments.Release;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.UnitTests.Services.Deployments.ReleaseServices;

public class ReleaseServiceCreateReleaseExceptionTests
{
    private readonly Mock<IMapper> _mapper = new();
    private readonly Mock<IReleaseDataProvider> _releaseDataProvider = new();
    private readonly Mock<IReleaseSelectedPackageDataProvider> _releaseSelectedPackageDataProvider = new();
    private readonly Mock<IDeploymentCompletionDataProvider> _deploymentCompletionDataProvider = new();
    private readonly Mock<IDeploymentSnapshotService> _deploymentSnapshotService = new();
    private readonly Mock<IProjectDataProvider> _projectDataProvider = new();
    private readonly Mock<IChannelDataProvider> _channelDataProvider = new();
    private readonly Mock<IChannelVersionRuleDataProvider> _channelVersionRuleDataProvider = new();
    private readonly Mock<IChannelVersionRuleValidator> _channelVersionRuleValidator = new();
    private readonly Mock<ILifecycleResolver> _lifecycleResolver = new();
    private readonly Mock<ILifecycleProgressionEvaluator> _progressionEvaluator = new();
    private readonly Mock<ILifeCycleDataProvider> _lifeCycleDataProvider = new();
    private readonly Mock<IEnvironmentDataProvider> _environmentDataProvider = new();
    private readonly Mock<IRepository> _repository = new();
    private readonly Mock<IDeploymentPackageReferenceService> _packageReferences = new();
    private readonly Mock<IExternalFeedPackageVersionService> _feedVersions = new();
    private readonly Mock<Squid.Core.Services.AiAgents.ICallerOriginAccessor> _origin = new();
    private readonly Mock<Squid.Core.Services.AiAgents.IAgentCallContext> _callContext = new();

    private ReleaseService CreateSut()
    {
        _packageReferences.Setup(x => x.GetPackageReferencesAsync(It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<PackageReferenceDto>());
        _repository.Setup(x => x.QueryNoTracking<ExternalFeed>(null)).Returns(Array.Empty<ExternalFeed>().BuildMock());

        _mapper.Setup(x => x.Map<ReleaseEntity>(It.IsAny<CreateReleaseCommand>()))
            .Returns(new ReleaseEntity());

        return new ReleaseService(
            _mapper.Object,
            _releaseDataProvider.Object,
            _releaseSelectedPackageDataProvider.Object,
            _deploymentCompletionDataProvider.Object,
            _deploymentSnapshotService.Object,
            new SensitiveVariableHandler(),
            _channelVersionRuleDataProvider.Object,
            _channelVersionRuleValidator.Object,
            _lifecycleResolver.Object,
            _progressionEvaluator.Object,
            _lifeCycleDataProvider.Object,
            _environmentDataProvider.Object,
            _repository.Object,
            new Mock<IResourceScopeFilter>().Object,
            new ReleaseDraftResolver(_projectDataProvider.Object, _channelDataProvider.Object, _releaseDataProvider.Object, _packageReferences.Object, _feedVersions.Object, _channelVersionRuleDataProvider.Object, _channelVersionRuleValidator.Object, _repository.Object),
            _origin.Object,
            _callContext.Object,
            new Mock<Squid.Core.Services.Publishing.PublicValueChecks.IReleasePublicValues>().Object,
            Mock.Of<Squid.Core.Services.Events.IDocumentChangeAnnotator>(),
            Mock.Of<IReleaseDeploymentAccess>());
    }

    [Fact]
    public async Task CreateReleaseAsync_ProjectNotFound_ThrowsReleaseProjectNotFoundException()
    {
        var sut = CreateSut();
        var command = ValidCommand();

        _projectDataProvider.Setup(x => x.GetProjectByIdAsync(command.ProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Project)null);

        var ex = await Should.ThrowAsync<ReleaseProjectNotFoundException>(
            () => sut.CreateReleaseAsync(command, CancellationToken.None));

        ex.ProjectId.ShouldBe(command.ProjectId);
    }

    [Fact]
    public async Task CreateReleaseAsync_ChannelNotFound_ThrowsReleaseChannelNotFoundException()
    {
        var sut = CreateSut();
        var command = ValidCommand();

        _projectDataProvider.Setup(x => x.GetProjectByIdAsync(command.ProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Project { Id = command.ProjectId, SpaceId = 1 });

        _channelDataProvider.Setup(x => x.GetChannelByIdAsync(command.ChannelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Channel)null);

        var ex = await Should.ThrowAsync<ReleaseChannelNotFoundException>(
            () => sut.CreateReleaseAsync(command, CancellationToken.None));

        ex.ChannelId.ShouldBe(command.ChannelId);
    }

    [Fact]
    public async Task CreateReleaseAsync_ChannelProjectMismatch_ThrowsReleaseChannelProjectMismatchException()
    {
        var sut = CreateSut();
        var command = ValidCommand();

        _projectDataProvider.Setup(x => x.GetProjectByIdAsync(command.ProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Project { Id = command.ProjectId, SpaceId = 1 });

        _channelDataProvider.Setup(x => x.GetChannelByIdAsync(command.ChannelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Channel { Id = command.ChannelId, ProjectId = 999, SpaceId = 1 });

        var ex = await Should.ThrowAsync<ReleaseChannelProjectMismatchException>(
            () => sut.CreateReleaseAsync(command, CancellationToken.None));

        ex.ChannelId.ShouldBe(command.ChannelId);
        ex.ExpectedProjectId.ShouldBe(command.ProjectId);
        ex.ActualProjectId.ShouldBe(999);
    }

    [Fact]
    public async Task CreateReleaseAsync_SpaceMismatch_ThrowsReleaseSpaceMismatchException()
    {
        var sut = CreateSut();
        var command = ValidCommand();

        _projectDataProvider.Setup(x => x.GetProjectByIdAsync(command.ProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Project { Id = command.ProjectId, SpaceId = 1 });

        _channelDataProvider.Setup(x => x.GetChannelByIdAsync(command.ChannelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Channel { Id = command.ChannelId, ProjectId = command.ProjectId, SpaceId = 2 });

        var ex = await Should.ThrowAsync<ReleaseSpaceMismatchException>(
            () => sut.CreateReleaseAsync(command, CancellationToken.None));

        ex.ProjectId.ShouldBe(command.ProjectId);
        ex.ChannelId.ShouldBe(command.ChannelId);
        ex.ProjectSpaceId.ShouldBe(1);
        ex.ChannelSpaceId.ShouldBe(2);
    }

    [Fact]
    public async Task CreateReleaseAsync_IgnoreChannelRules_ProjectDisallows_ThrowsChannelRulesCannotBeIgnoredException()
    {
        var sut = CreateSut();
        var command = ValidCommand();
        command.IgnoreChannelRules = true;

        SetupValidProjectAndChannel(new Project { Id = command.ProjectId, SpaceId = 1, AllowIgnoreChannelRules = false });

        var ex = await Should.ThrowAsync<ChannelRulesCannotBeIgnoredException>(
            () => sut.CreateReleaseAsync(command, CancellationToken.None));

        ex.ProjectId.ShouldBe(command.ProjectId);
    }

    [Fact]
    public async Task CreateReleaseAsync_IgnoreChannelRules_ProjectAllows_SkipsValidation()
    {
        var sut = CreateSut();
        var command = ValidCommand();
        command.IgnoreChannelRules = true;
        command.SelectedPackages = new List<CreateReleaseSelectedPackageDto>
        {
            new() { ActionName = "Deploy", Version = "999.0.0-rc1" }
        };

        SetupValidProjectAndChannel(new Project { Id = command.ProjectId, SpaceId = 1, AllowIgnoreChannelRules = true });
        SetupRulesWithViolations();

        // Pipeline continues past validation (may fail downstream — that's fine, we only verify validation is skipped)
        try { await sut.CreateReleaseAsync(command, CancellationToken.None); } catch { }

        _channelVersionRuleDataProvider.Verify(x => x.GetRulesByChannelIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateReleaseAsync_IgnoreChannelRulesFalse_StillValidates()
    {
        var sut = CreateSut();
        var command = ValidCommand();
        command.IgnoreChannelRules = false;
        command.SelectedPackages = new List<CreateReleaseSelectedPackageDto>
        {
            new() { ActionName = "Deploy", Version = "999.0.0-rc1" }
        };

        SetupValidProjectAndChannel(new Project { Id = command.ProjectId, SpaceId = 1, AllowIgnoreChannelRules = true });
        SetupRulesWithViolations();

        await Should.ThrowAsync<ReleaseVersionRuleViolationException>(
            () => sut.CreateReleaseAsync(command, CancellationToken.None));
    }

    [Theory]
    [InlineData(true, false)]   // historical Octopus import: today's channel rules and the ignore permission are both bypassed
    [InlineData(false, true)]   // every other caller keeps today's behaviour: the rules still apply
    public async Task HistoricalImport_BypassesChannelRules(bool isHistoricalImport, bool expectViolation)
    {
        var sut = CreateSut();
        var command = ValidCommand();
        command.IsHistoricalImport = isHistoricalImport;
        command.SelectedPackages = new List<CreateReleaseSelectedPackageDto> { new() { ActionName = "Deploy", Version = "999.0.0-rc1" } };

        SetupValidProjectAndChannel(new Project { Id = command.ProjectId, SpaceId = 1, AllowIgnoreChannelRules = false });
        SetupRulesWithViolations();

        var exception = await Record.ExceptionAsync(() => sut.CreateReleaseAsync(command, CancellationToken.None));

        (exception is ReleaseVersionRuleViolationException).ShouldBe(expectViolation);
        exception.ShouldNotBeOfType<ChannelRulesCannotBeIgnoredException>();
        _channelVersionRuleDataProvider.Verify(x => x.GetRulesByChannelIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), isHistoricalImport ? Times.Never() : Times.Once());
    }

    [Fact]
    public void IsHistoricalImport_IsNeverBoundFromTheApi()
    {
        var command = System.Text.Json.JsonSerializer.Deserialize<CreateReleaseCommand>("{\"IsHistoricalImport\":true,\"Version\":\"1.0.0\"}");

        command.IsHistoricalImport.ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreateReleaseAsync_SelectedPackageBlankVersion_Throws(string version)
    {
        var sut = CreateSut();
        var command = ValidCommand();
        command.SelectedPackages =
        [
            new CreateReleaseSelectedPackageDto
            {
                ActionName = "Deploy a Package",
                PackageReferenceName = "Newtonsoft.Json",
                Version = version,
                FeedId = 7
            }
        ];

        SetupValidProjectAndChannel(new Project { Id = command.ProjectId, SpaceId = 1 });
        SetupSuccessfulCreatePipeline();

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => sut.CreateReleaseAsync(command, CancellationToken.None));

        ex.Message.ShouldContain("Package version is required");
        ex.Message.ShouldContain("Deploy a Package");
        ex.Message.ShouldContain("Newtonsoft.Json");

        _releaseSelectedPackageDataProvider.Verify(
            x => x.InsertAllAsync(It.IsAny<IEnumerable<ReleaseSelectedPackage>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CreateReleaseAsync_SelectedPackage_PersistsFeedIdPackageReferenceNameAndVersion()
    {
        var sut = CreateSut();
        var command = ValidCommand();
        command.SelectedPackages =
        [
            new CreateReleaseSelectedPackageDto
            {
                ActionName = "Deploy a Package",
                PackageReferenceName = "Newtonsoft.Json",
                Version = "13.0.3",
                FeedId = 42
            }
        ];

        SetupValidProjectAndChannel(new Project { Id = command.ProjectId, SpaceId = 1 });
        SetupSuccessfulCreatePipeline(releaseId: 1001);

        IEnumerable<ReleaseSelectedPackage> inserted = null;
        _releaseSelectedPackageDataProvider
            .Setup(x => x.InsertAllAsync(It.IsAny<IEnumerable<ReleaseSelectedPackage>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ReleaseSelectedPackage>, CancellationToken>((packages, _) => inserted = packages.ToList())
            .Returns(Task.CompletedTask);

        await sut.CreateReleaseAsync(command, CancellationToken.None);

        inserted.ShouldNotBeNull();
        var package = inserted.ShouldHaveSingleItem();
        package.ReleaseId.ShouldBe(1001);
        package.ActionName.ShouldBe("Deploy a Package");
        package.PackageReferenceName.ShouldBe("Newtonsoft.Json");
        package.Version.ShouldBe("13.0.3");
        package.FeedId.ShouldBe(42);
    }

    [Fact]
    public async Task CreateReleaseAsync_HistoricalCreatedDate_PersistsRequestedTimestamp()
    {
        var sut = CreateSut();
        var command = ValidCommand();
        var historicalCreatedDate = DateTimeOffset.Parse("2024-06-01T12:30:00Z");
        command.HistoricalCreatedDate = historicalCreatedDate;

        SetupValidProjectAndChannel(new Project { Id = command.ProjectId, SpaceId = 1 });
        SetupSuccessfulCreatePipeline(releaseId: 1001);

        await sut.CreateReleaseAsync(command, CancellationToken.None);

        _repository.Verify(
            x => x.ExecuteUpdateAsync<ReleaseEntity>(
                It.IsAny<System.Linq.Expressions.Expression<Func<ReleaseEntity, bool>>>(),
                It.IsAny<System.Linq.Expressions.Expression<Func<Microsoft.EntityFrameworkCore.Query.SetPropertyCalls<ReleaseEntity>, Microsoft.EntityFrameworkCore.Query.SetPropertyCalls<ReleaseEntity>>>>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CreateReleaseAsync_WithoutHistoricalCreatedDate_DoesNotRewriteCreatedDate()
    {
        var sut = CreateSut();
        var command = ValidCommand();

        SetupValidProjectAndChannel(new Project { Id = command.ProjectId, SpaceId = 1 });
        SetupSuccessfulCreatePipeline(releaseId: 1001);

        await sut.CreateReleaseAsync(command, CancellationToken.None);

        _repository.Verify(
            x => x.ExecuteUpdateAsync<ReleaseEntity>(
                It.IsAny<System.Linq.Expressions.Expression<Func<ReleaseEntity, bool>>>(),
                It.IsAny<System.Linq.Expressions.Expression<Func<Microsoft.EntityFrameworkCore.Query.SetPropertyCalls<ReleaseEntity>, Microsoft.EntityFrameworkCore.Query.SetPropertyCalls<ReleaseEntity>>>>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // A package step whose feed holds nothing: an AI agent's own request is refused (its preview said so); anyone else's release is stored as it always
    // was, with no selection for that step, and answered with a warning.
    [Theory]
    [InlineData(true, true, true)]     // an AI agent's own call → refused
    [InlineData(true, false, false)]   // an AI agent's key, but a message a handler sends in turn → stored with a warning
    [InlineData(false, true, false)]   // a person, a script, the UI → stored with a warning
    public async Task APackageWithNoVersion_RefusesOnlyAnAgentsOwnCall(bool aiAgent, bool submitted, bool refused)
    {
        var sut = CreateSut();
        var command = ValidCommand();
        _origin.SetupGet(x => x.IsAiAgent).Returns(aiAgent);
        _callContext.Setup(x => x.IsSubmitted(command)).Returns(submitted);
        _packageReferences.Setup(x => x.GetPackageReferencesAsync(It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<CancellationToken>())).ReturnsAsync([new PackageReferenceDto { ActionName = "Deploy web", PackageReferenceName = "web", PackageId = "web", FeedId = 7 }]);
        _feedVersions.Setup(x => x.ReadAllVersionsAsync(7, "web", It.IsAny<CancellationToken>())).ReturnsAsync(Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion.FeedVersionListing.Of([]));
        SetupValidProjectAndChannel(new Project { Id = command.ProjectId, SpaceId = 1 });
        SetupSuccessfulCreatePipeline();

        var exception = await Record.ExceptionAsync(async () =>
        {
            var created = await sut.CreateReleaseAsync(command, CancellationToken.None);

            created.Warnings.ShouldHaveSingleItem().ShouldSatisfyAllConditions(w => w.Key.ShouldBe("Deploy web"), w => w.Field.ShouldBe("SelectedPackages"), w => w.Message.ShouldContain("holds no version"));
        });

        if (refused) exception.ShouldBeOfType<ReleasePackageVersionsUnresolvedException>();
        else exception.ShouldBeNull();

        _releaseSelectedPackageDataProvider.Verify(x => x.InsertAllAsync(It.IsAny<IEnumerable<ReleaseSelectedPackage>>(), It.IsAny<CancellationToken>()), Times.Never, "no selection is stored for a step without a version");
    }

    private void SetupValidProjectAndChannel(Project project)
    {
        _projectDataProvider.Setup(x => x.GetProjectByIdAsync(project.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(project);

        _channelDataProvider.Setup(x => x.GetChannelByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Channel { Id = 2, ProjectId = project.Id, SpaceId = project.SpaceId });
    }

    private void SetupSuccessfulCreatePipeline(int releaseId = 1)
    {
        _channelVersionRuleDataProvider
            .Setup(x => x.GetRulesByChannelIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ChannelVersionRule>());

        _releaseDataProvider
            .Setup(x => x.GetReleaseByVersionAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ReleaseEntity)null);

        _deploymentSnapshotService
            .Setup(x => x.SnapshotVariableSetFromReleaseAsync(It.IsAny<ReleaseEntity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Squid.Message.Models.Deployments.Snapshots.VariableSetSnapshotDto { Id = 10 });
        _deploymentSnapshotService
            .Setup(x => x.SnapshotProcessFromReleaseAsync(It.IsAny<ReleaseEntity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Squid.Message.Models.Deployments.Snapshots.DeploymentProcessSnapshotDto { Id = 20 });

        _releaseDataProvider
            .Setup(x => x.CreateReleaseAsync(It.IsAny<ReleaseEntity>(), true, It.IsAny<CancellationToken>()))
            .Callback<ReleaseEntity, bool, CancellationToken>((release, _, _) => release.Id = releaseId)
            .Returns(Task.CompletedTask);

        _mapper
            .Setup(x => x.Map<Squid.Message.Models.Deployments.Release.ReleaseDto>(It.IsAny<ReleaseEntity>()))
            .Returns(new Squid.Message.Models.Deployments.Release.ReleaseDto { Id = releaseId });
    }

    private void SetupRulesWithViolations()
    {
        var rules = new List<ChannelVersionRule>
        {
            new() { Id = 1, ChannelId = 2, ActionNames = "Deploy", VersionRange = "[1.0,2.0)", PreReleaseTag = "" }
        };

        _channelVersionRuleDataProvider.Setup(x => x.GetRulesByChannelIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(rules);

        _channelVersionRuleValidator.Setup(x => x.Validate(It.IsAny<List<ChannelVersionRule>>(), It.IsAny<List<SelectedPackageInfo>>()))
            .Returns(new List<ChannelVersionRuleViolation>
            {
                new("Deploy", "999.0.0-rc1", "version range [1.0,2.0)")
            });
    }

    private static CreateReleaseCommand ValidCommand() => new()
    {
        Version = "1.0.0",
        ProjectId = 1,
        ChannelId = 2
    };
}
