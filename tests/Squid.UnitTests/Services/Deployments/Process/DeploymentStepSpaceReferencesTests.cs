using System.Linq;
using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Process.Step;
using Squid.Core.Services.Spaces;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;

namespace Squid.UnitTests.Services.Deployments.Process;

/// <summary>
/// A step's run-in and skip-in environments are checked as one kind and its channels as another, in the space of the step's process: a new
/// step keeps nothing, a write to an existing step keeps what every action of that step already stores.
/// </summary>
public class DeploymentStepSpaceReferencesTests
{
    private const int Space = 3;
    private const int ProcessId = 50;
    private const int StepId = 60;

    private readonly Mock<IRepository> _repository = new();
    private readonly Mock<ISpaceReferenceValidator> _validator = new();
    private readonly DeploymentStepSpaceReferences _sut;

    public DeploymentStepSpaceReferencesTests()
    {
        _sut = new DeploymentStepSpaceReferences(_repository.Object, _validator.Object);

        Seed(new DeploymentProcess { Id = ProcessId, SpaceId = Space });
        Seed(new DeploymentStep { Id = StepId, ProcessId = ProcessId });
        Seed(new DeploymentAction { Id = 1, StepId = StepId }, new DeploymentAction { Id = 2, StepId = StepId }, new DeploymentAction { Id = 3, StepId = 99 });
        Seed(new ActionEnvironment { ActionId = 1, EnvironmentId = 8 }, new ActionEnvironment { ActionId = 3, EnvironmentId = 70 });
        Seed(new ActionExcludedEnvironment { ActionId = 2, EnvironmentId = 9 });
        Seed(new ActionChannel { ActionId = 2, ChannelId = 21 }, new ActionChannel { ActionId = 3, ChannelId = 71 });
    }

    private static CreateOrUpdateDeploymentActionModel Action(int[] environments, int[] excluded, int[] channels) => new() { Environments = environments?.ToList(), ExcludedEnvironments = excluded?.ToList(), Channels = channels?.ToList() };

    private static CreateOrUpdateDeploymentActionModel[] Actions() => [Action([5], [6], [20]), Action([8], null, [21])];

    [Fact]
    public async Task ANewStep_IsCheckedInItsProcessSpace_WithNothingStored()
    {
        await _sut.EnsureInProcessSpaceAsync(ProcessId, Actions(), CancellationToken.None);

        VerifyChecked(ResourceKind.Environment, [5, 6, 8], []);
        VerifyChecked(ResourceKind.Channel, [20, 21], []);
        _validator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AnExistingStep_IsCheckedInItsProcessSpace_KeepingWhatItsActionsStore()
    {
        await _sut.EnsureInStepSpaceAsync(StepId, Actions(), CancellationToken.None);

        VerifyChecked(ResourceKind.Environment, [5, 6, 8], [8, 9]);
        VerifyChecked(ResourceKind.Channel, [20, 21], [21]);
        _validator.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(404, 0)]
    [InlineData(ProcessId, Space)]
    public async Task AProcessThatDoesNotExist_IsOfNoSpace(int processId, int expectedSpace)
    {
        await _sut.EnsureInProcessSpaceAsync(processId, [Action([5], [], [])], CancellationToken.None);

        _validator.Verify(v => v.EnsureInSpaceAsync(expectedSpace, ResourceKind.Environment, It.IsAny<IEnumerable<int>>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ActionsWithoutConditions_LookNothingUp()
    {
        await _sut.EnsureInProcessSpaceAsync(ProcessId, [Action([], null, []), null], CancellationToken.None);
        await _sut.EnsureInStepSpaceAsync(StepId, null, CancellationToken.None);

        _validator.VerifyNoOtherCalls();
        _repository.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(SpecialVariables.Action.GitRepositoryUrl, "http://example.com/scripts.git", "HTTPS repository")]
    [InlineData(SpecialVariables.Action.GitRepositoryUrl, "https://example.com/scripts.git?key=value", "HTTPS repository")]
    [InlineData(SpecialVariables.Action.GitReference, "refs/heads/main", "branch, tag or commit SHA")]
    [InlineData(SpecialVariables.Action.ScriptPath, "/scripts/deploy.sh", "relative path")]
    public async Task RunScriptSave_RejectsInvalidLiteralGitConfiguration(string key, string value, string message)
    {
        var action = Script(SpecialVariables.ScriptSources.GitRepository, (key, value));

        var exception = await Should.ThrowAsync<DeploymentValidationException>(
            () => _sut.EnsureInProcessSpaceAsync(ProcessId, [action], CancellationToken.None));

        exception.Message.ShouldContain(message);
        _repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RunScriptSave_LeavesGitHostPolicyToTheReader()
    {
        var action = Script(SpecialVariables.ScriptSources.GitRepository,
            (SpecialVariables.Action.GitRepositoryUrl, "https://localhost/scripts.git"));

        await _sut.EnsureInProcessSpaceAsync(ProcessId, [action], CancellationToken.None);

        _validator.VerifyNoOtherCalls();
        _repository.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(SpecialVariables.ScriptSources.Inline)]
    [InlineData(SpecialVariables.ScriptSources.Package)]
    [InlineData("#{Source}")]
    public async Task RunScriptSave_RejectsAFeedFromAnotherSpace_WhicheverSourceIsSaved(string source)
    {
        Seed(new ExternalFeed { Id = 41, SpaceId = Space + 1, FeedType = "NuGet" });
        var action = Script(source,
            (SpecialVariables.Action.PackageFeedId, "41"),
            (SpecialVariables.Action.ScriptBody, "echo inline"));

        var exception = await Should.ThrowAsync<DeploymentValidationException>(
            () => _sut.EnsureInProcessSpaceAsync(ProcessId, [action], CancellationToken.None));

        exception.Message.ShouldContain("space");
    }

    [Fact]
    public async Task InlineUpdate_AllowsTheSameStaleFeed_ByIdOrLegacyPosition()
    {
        SeedLegacyScript();
        var action = Script(SpecialVariables.ScriptSources.Inline,
            (SpecialVariables.Action.PackageFeedId, "41"), (SpecialVariables.Action.ScriptBody, "echo updated"));
        action.Name = "Renamed";
        await _sut.EnsureInStepSpaceAsync(StepId, [action], CancellationToken.None);

        action.Id = 1;
        await _sut.EnsureInStepSpaceAsync(StepId, [action], CancellationToken.None);
        _repository.Verify(r => r.QueryNoTracking(It.IsAny<Expression<Func<ExternalFeed, bool>>>()), Times.Never);
    }

    [Theory]
    [InlineData(1, "42", SpecialVariables.ScriptSources.Inline)]
    [InlineData(2, "41", SpecialVariables.ScriptSources.Inline)]
    [InlineData(1, "41", SpecialVariables.ScriptSources.Package)]
    public async Task Update_RejectsChangedMovedOrActivatedStaleFeed(int actionId, string feedId, string source)
    {
        SeedLegacyScript();
        var action = Script(source, (SpecialVariables.Action.PackageFeedId, feedId));
        action.Id = actionId;
        await Should.ThrowAsync<DeploymentValidationException>(() => _sut.EnsureInStepSpaceAsync(StepId, [action], CancellationToken.None));
    }

    private void SeedLegacyScript()
    {
        Seed(new DeploymentAction { Id = 1, StepId = StepId, ActionType = SpecialVariables.ActionTypes.Script, ActionOrder = 1 },
            new DeploymentAction { Id = 2, StepId = StepId, ActionType = SpecialVariables.ActionTypes.Script, ActionOrder = 2 });
        Seed(new DeploymentActionProperty { ActionId = 1, PropertyName = SpecialVariables.Action.PackageFeedId.ToLowerInvariant(), PropertyValue = "41" });
        Seed(new ExternalFeed { Id = 42, SpaceId = Space + 1, FeedType = "NuGet" });
    }

    [Fact]
    public async Task RunScriptSave_RejectsConflictingFeedPropertiesWithDifferentKeyCasing()
    {
        var action = Script(SpecialVariables.ScriptSources.Inline,
            (SpecialVariables.Action.PackageFeedId, "15"),
            (SpecialVariables.Action.PackageFeedId.ToLowerInvariant(), "16"));

        var exception = await Should.ThrowAsync<DeploymentValidationException>(
            () => _sut.EnsureInProcessSpaceAsync(ProcessId, [action], CancellationToken.None));

        exception.Message.ShouldContain(SpecialVariables.Action.PackageFeedId);
        _repository.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("deploy.sh")]
    [InlineData("#{ScriptFile}")]
    public async Task RunScriptSave_RejectsRegistryFeedForAVariablePackageSource(string file)
    {
        Seed(new ExternalFeed { Id = 16, SpaceId = Space, FeedType = "Docker" });
        var action = Script("#{Source}",
            (SpecialVariables.Action.ScriptFileName, file),
            (SpecialVariables.Action.PackageFeedId, "16"));

        var exception = await Should.ThrowAsync<DeploymentValidationException>(
            () => _sut.EnsureInProcessSpaceAsync(ProcessId, [action], CancellationToken.None));

        exception.Message.ShouldContain("Docker");
    }

    [Fact]
    public async Task RunScriptSave_AcceptsAnArchiveFeedForAVariablePackageSource()
    {
        Seed(new ExternalFeed { Id = 17, SpaceId = Space, FeedType = "NuGet" });
        var action = Script("#{Source}",
            (SpecialVariables.Action.ScriptFileName, "deploy.sh"),
            (SpecialVariables.Action.PackageFeedId, "17"));

        await _sut.EnsureInProcessSpaceAsync(ProcessId, [action], CancellationToken.None);
    }

    [Theory]
    [InlineData("Docker")]
    [InlineData("Helm")]
    public async Task RunScriptSave_RejectsRegistryFeedForPackageScript(string feedType)
    {
        Seed(new ExternalFeed { Id = 15, SpaceId = Space, FeedType = feedType });
        var action = Script(SpecialVariables.ScriptSources.Package, (SpecialVariables.Action.PackageFeedId, "15"));

        var exception = await Should.ThrowAsync<DeploymentValidationException>(
            () => _sut.EnsureInProcessSpaceAsync(ProcessId, [action], CancellationToken.None));

        exception.Message.ShouldContain(feedType);
    }

    [Fact]
    public async Task RunScriptSave_AcceptsVariableGitSettingsWithoutLookingThemUp()
    {
        var action = Script(SpecialVariables.ScriptSources.GitRepository,
            (SpecialVariables.Action.GitRepositoryUrl, "#{RepositoryUrl}"),
            (SpecialVariables.Action.GitReference, "#{Reference}"),
            (SpecialVariables.Action.ScriptPath, "#{ScriptPath}"));

        await _sut.EnsureInProcessSpaceAsync(ProcessId, [action], CancellationToken.None);

        _repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RunScriptSave_KeepsLegacyBodyWithAnUnusedPackageSource()
    {
        Seed(new ExternalFeed { Id = 15, SpaceId = Space, FeedType = "Docker" });
        var action = Script(SpecialVariables.ScriptSources.Package,
            (SpecialVariables.Action.ScriptBody, "echo legacy"),
            (SpecialVariables.Action.PackageFeedId, "15"));

        await _sut.EnsureInProcessSpaceAsync(ProcessId, [action], CancellationToken.None);
    }

    private static CreateOrUpdateDeploymentActionModel Script(string source, params (string Name, string Value)[] properties) => new()
    {
        ActionType = SpecialVariables.ActionTypes.Script,
        Properties = [new ActionPropertyModel { PropertyName = SpecialVariables.Action.ScriptSource, PropertyValue = source },
            .. properties.Select(property => new ActionPropertyModel { PropertyName = property.Name, PropertyValue = property.Value })]
    };

    private void VerifyChecked(ResourceKind kind, int[] ids, int[] stored) => _validator.Verify(v => v.EnsureInSpaceAsync(Space, kind, It.Is<IEnumerable<int>>(actual => actual.OrderBy(i => i).SequenceEqual(ids)), It.Is<IEnumerable<int>>(actual => actual.OrderBy(i => i).SequenceEqual(stored)), It.IsAny<CancellationToken>()), Times.Once);

    private void Seed<T>(params T[] rows) where T : class, IEntity
    {
        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<T, bool>>>())).Returns((Expression<Func<T, bool>> predicate) => (predicate == null ? rows.AsQueryable() : rows.AsQueryable().Where(predicate)).BuildMock());
    }
}
