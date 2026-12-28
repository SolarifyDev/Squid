using System.Linq;
using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.ProjectTriggers.GitRepositories;
using Squid.Message.Enums;

namespace Squid.UnitTests.Services.ProjectTriggers;

public class GitTriggerSourceServiceTests
{
    private const int ProjectId = 7;
    private const int ProcessId = 80;

    private readonly Mock<IRepository> _repository = new();
    private readonly GitTriggerSourceService _sut;

    public GitTriggerSourceServiceTests()
    {
        _sut = new GitTriggerSourceService(_repository.Object);
        Seed(new Project { Id = ProjectId, SpaceId = 1, DeploymentProcessId = ProcessId });
        Seed(new DeploymentProcess { Id = ProcessId - 2, ProjectId = ProjectId, SpaceId = 1, ProcessKind = DeploymentProcessKind.Runbook, OwnerId = 42 },
            new DeploymentProcess { Id = ProcessId - 1, ProjectId = ProjectId, SpaceId = 1 },
            new DeploymentProcess { Id = ProcessId, ProjectId = ProjectId, SpaceId = 1 });
        Seed<DeploymentStep>();
        Seed<DeploymentAction>();
        Seed<DeploymentActionProperty>();
        Seed<DeploymentStepProperty>();
    }

    [Fact]
    public async Task AnActionGitProperty_BecomesAnAvailableSourceWithItsBranch()
    {
        var (step, action) = AddAction(includeRepository: true);

        var sources = await _sut.ListAsync(ProjectId, 1, null, CancellationToken.None);

        var source = sources.ShouldHaveSingleItem();
        source.RepositoryUrl.ShouldBe("https://example.com/team/repo.git");
        source.DefaultBranch.ShouldBe("release");
        source.IsAvailable.ShouldBeTrue();
        source.UnavailableReason.ShouldBeNull();
        source.StepId.ShouldBe(step.Id);
        source.ActionName.ShouldBe(action.Name);
        source.StepNames.ShouldBe([step.Name]);
        source.ActionNames.ShouldBe([action.Name]);
        source.GitDependencyName.ShouldBeEmpty();
    }

    [Fact]
    public async Task StepPropertiesAreUsed_WhenTheActionHasNoGitProperty()
    {
        var (step, _) = AddAction(includeRepository: false);
        Seed(new DeploymentStepProperty { StepId = step.Id, PropertyName = "Git.RepositoryUrl", PropertyValue = "https://example.com/team/from-step.git" });

        var source = (await _sut.ListAsync(ProjectId, 1, null, CancellationToken.None)).ShouldHaveSingleItem();

        source.RepositoryUrl.ShouldBe("https://example.com/team/from-step.git");
        source.DefaultBranch.ShouldBeNull();
        source.IsAvailable.ShouldBeFalse();
        source.UnavailableReason.ShouldContain("branch");
    }

    [Fact]
    public async Task EvenAnIncorrectProjectPointerCannotExposeARunbook()
    {
        var (step, _) = AddAction(includeRepository: true);
        step.ProcessId = ProcessId - 2;
        _rows[typeof(Project)].Cast<Project>().Single().DeploymentProcessId = step.ProcessId;
        (await _sut.ListAsync(ProjectId, 1, null, default)).ShouldBeEmpty();
    }

    [Fact]
    public async Task TheSameRepositoryAcrossActions_IsMerged()
    {
        var (firstStep, firstAction) = AddAction(includeRepository: true);
        var (secondStep, secondAction) = AddAction(includeRepository: true,
            url: " https://example.com/team/repo.git/ ", branch: " release ");

        var source = (await _sut.ListAsync(ProjectId, 1, null, CancellationToken.None)).ShouldHaveSingleItem();

        source.DeploymentActionIds.ShouldBe([firstAction.Id, secondAction.Id], ignoreOrder: true);
        source.StepIds.ShouldBe([firstStep.Id, secondStep.Id], ignoreOrder: true);
    }

    [Theory]
    [InlineData("Inline")]
    [InlineData("Package")]
    public async Task AStepWithAnExplicitNonGitScriptSource_IsNotOffered(string scriptSource)
    {
        var (_, action) = AddAction(includeRepository: true);
        Seed(new DeploymentActionProperty { ActionId = action.Id, PropertyName = "Squid.Action.Script.ScriptSource", PropertyValue = scriptSource });

        (await _sut.ListAsync(ProjectId, 1, null, default)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AProcessFromAnotherProjectOrSpace_IsNotRead()
    {
        AddAction(includeRepository: true);

        (await _sut.ListAsync(ProjectId + 1, 1, null, default)).ShouldBeEmpty();
        (await _sut.ListAsync(ProjectId, 2, null, default)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("https://example.com/team/repo.git#secret")]
    [InlineData("https://example.com/team/repo.git?token=secret")]
    [InlineData("https://user:secret@example.com/team/repo.git")]
    public async Task ARepositoryUrlWithEmbeddedCredentials_IsNotReturnedToProjectViewers(string url)
    {
        AddAction(includeRepository: true, url: url);

        (await _sut.ListAsync(ProjectId, 1, null, default)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ADisabledActionOrStep_IsNotASource()
    {
        var (_, action) = AddAction(includeRepository: true);
        action.IsDisabled = true;
        var (step, _) = AddAction(includeRepository: true);
        step.IsDisabled = true;

        (await _sut.ListAsync(ProjectId, 1, null, CancellationToken.None)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("ssh://user:secret@example.com/team/repo.git")]
    [InlineData("malformed secret")]
    [InlineData("ssh://git@example.com/team/repo.git")]
    [InlineData("#{Project.GitUrl}")]
    public async Task AnUnsupportedRepositoryUrl_IsListedButUnavailable(string url)
    {
        AddAction(includeRepository: true, url: url);

        var source = (await _sut.ListAsync(ProjectId, 1, null, CancellationToken.None)).ShouldHaveSingleItem();

        source.IsAvailable.ShouldBeFalse();
        source.UnavailableReason.ShouldNotBeNullOrWhiteSpace();
        source.RepositoryUrl.ShouldBeNull();
        (await _sut.ListAsync(ProjectId, 1, "secret", default)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnInvalidBranch_IsUnavailable()
    {
        AddAction(includeRepository: true, branch: "refs/heads/main");

        var source = (await _sut.ListAsync(ProjectId, 1, null, CancellationToken.None)).ShouldHaveSingleItem();

        source.IsAvailable.ShouldBeFalse();
        source.UnavailableReason.ShouldContain("branch");
    }

    [Fact]
    public async Task KeywordFiltersOnRepositoryBranchStepAndAction()
    {
        AddAction(includeRepository: true);

        (await _sut.ListAsync(ProjectId, 1, "repo.git", CancellationToken.None)).Count.ShouldBe(1);
        (await _sut.ListAsync(ProjectId, 1, "release", CancellationToken.None)).Count.ShouldBe(1);
        (await _sut.ListAsync(ProjectId, 1, "deploy-web", CancellationToken.None)).Count.ShouldBe(1);
        (await _sut.ListAsync(ProjectId, 1, "Run script", CancellationToken.None)).Count.ShouldBe(1);
        (await _sut.ListAsync(ProjectId, 1, "nothing-matches", CancellationToken.None)).ShouldBeEmpty();
    }

    private (DeploymentStep Step, DeploymentAction Action) AddAction(
        bool includeRepository, string url = "https://example.com/team/repo.git", string branch = "release")
    {
        var step = new DeploymentStep { Id = ++_next, ProcessId = ProcessId, Name = "deploy-web", StepOrder = 1 };
        var action = new DeploymentAction { Id = ++_next + 500, StepId = step.Id, Name = "Run script", ActionOrder = 1 };
        Seed(step);
        Seed(action);

        if (includeRepository)
        {
            Seed(
                new DeploymentActionProperty { ActionId = action.Id, PropertyName = "Squid.Action.Git.RepositoryUrl", PropertyValue = url },
                new DeploymentActionProperty { ActionId = action.Id, PropertyName = "Squid.Action.Git.Reference", PropertyValue = branch });
        }

        return (step, action);
    }

    private static int _next = 1000;

    private readonly Dictionary<Type, List<object>> _rows = new();

    private void Seed<T>(params T[] rows) where T : class, IEntity
    {
        if (!_rows.TryGetValue(typeof(T), out var stored)) _rows[typeof(T)] = stored = new List<object>();
        stored.AddRange(rows);

        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<T, bool>>>()))
            .Returns((Expression<Func<T, bool>> predicate) =>
            {
                var query = stored.Cast<T>().AsQueryable();
                return (predicate == null ? query : query.Where(predicate)).BuildMock();
            });
    }
}
