using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Publishing;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>The preview of applying a plan: what the apply would do to the project and its process, found by the apply's own checks, and nothing written.</summary>
public partial class DeploymentPlanApplierTests
{
    public enum ProjectState { None, SamePlan, ChangedPlan, ChangedPlanWithARelease }

    [Theory]
    [InlineData(ProjectState.None, PublishProcessChange.Create)]
    [InlineData(ProjectState.SamePlan, PublishProcessChange.Keep)]
    [InlineData(ProjectState.ChangedPlan, PublishProcessChange.Rebuild)]
    [InlineData(ProjectState.ChangedPlanWithARelease, PublishProcessChange.Keep)]
    public async Task Preview_SaysWhatTheApplyWouldDoToTheProcess_AndWritesNothing(ProjectState state, PublishProcessChange expected)
    {
        var plan = Plan("echo new");

        GivenProject(state, plan);

        var preview = await Applier().PreviewAsync(Versioned(Application(plan, name: "My App")), CancellationToken.None);

        preview.Process.ShouldBe(expected);
        preview.ProjectCreated.ShouldBe(state == ProjectState.None);
        (preview.ProjectId, preview.ProjectName, preview.ChannelId).ShouldBe(state == ProjectState.None ? (null, "My App", null) : (ProjectId, "Existing", ChannelId));
        NothingWasWritten();
    }

    // Remove-the-call-site check: each refusal is the apply's own, so the preview and the apply cannot disagree on what is allowed.
    public enum Refusal { NameTaken, ExistingProjectOutOfScope, DefaultGroupOutOfScope, NoLifecycle, RoleNoStepTargets }

    [Theory]
    [InlineData(Refusal.NameTaken, typeof(PublishProjectNameConflictException))]
    [InlineData(Refusal.ExistingProjectOutOfScope, typeof(PermissionDeniedException))]
    [InlineData(Refusal.DefaultGroupOutOfScope, typeof(PermissionDeniedException))]
    [InlineData(Refusal.NoLifecycle, typeof(PublishDefaultsMissingException))]
    [InlineData(Refusal.RoleNoStepTargets, typeof(PublishTargetRolesConflictException))]
    public async Task Preview_RefusesWhatTheApplyRefuses(Refusal refusal, Type expected)
    {
        var plan = Plan();

        GivenRefusal(refusal);

        (await Should.ThrowAsync<Exception>(() => Applier().PreviewAsync(Application(plan), CancellationToken.None))).ShouldBeOfType(expected);
        (await Should.ThrowAsync<Exception>(() => Applier().ApplyAsync(Application(plan), CancellationToken.None))).ShouldBeOfType(expected);
    }

    [Theory]
    [InlineData("8080", false)]
    [InlineData("9090", true)]
    [InlineData(null, true)]
    public async Task Preview_OfAnExistingProject_ListsItsStepsInOrder_AndSaysWhetherAnInputChanges(string stored, bool changes)
    {
        GivenProject(ProjectState.SamePlan, Plan());
        ProcessHas([Step(3, 2), Step(1, 1), Step(2, 3)], Owned(1), Owned(2), Roles(1, "web,edge"), Roles(2, "web,edge"), Roles(3, "db"));
        _published.Setup(p => p.FindEnvironmentVariableValueAsync(It.IsAny<int>(), "Squid.Publish.Input.hostPort", EnvironmentId, It.IsAny<CancellationToken>())).ReturnsAsync(stored);

        var preview = await Applier().PreviewAsync(Application(Plan()), CancellationToken.None);

        preview.ExistingSteps.Select(s => (s.Id, s.Owned, string.Join(",", s.TargetRoles))).ShouldBe([(1, true, "web,edge"), (3, false, "db"), (2, true, "web,edge")]);
        preview.InputsChanged.ShouldBe(changes);
        preview.ProjectLastModified.ShouldNotBeNull();
        NothingWasWritten();
    }

    [Fact]
    public async Task Preview_OfAnExistingProject_KeepsTheRolesItsStepsAlreadyTarget()
    {
        GivenProject(ProjectState.SamePlan, Plan());
        ProcessHas([Step(1, 1), Step(2, 2)], Owned(1), Owned(2), Roles(1, "web,edge,api"), Roles(2, "web,edge,api"));

        var preview = await Applier().PreviewAsync(Application(Plan()), CancellationToken.None);

        preview.Plan.Steps.ShouldAllBe(s => s.TargetRoles.SequenceEqual(new[] { "web", "edge", "api" }));
    }

    private static PlanApplication Versioned(PlanApplication application)
    {
        application.PackageVersion = "1.0.0";

        return application;
    }

    private void GivenProject(ProjectState state, DeploymentPlan plan)
    {
        if (state == ProjectState.None) return;

        var hash = state == ProjectState.SamePlan ? DeploymentPlanFingerprint.Of(plan) : DeploymentPlanFingerprint.Of(Plan("echo old"));
        var project = new ProjectEntity { Id = ProjectId, SpaceId = SpaceId, Name = "Existing", DeploymentProcessId = ProcessId, Json = new PublishedProjectMarker("Acme.Web", "static-site", hash).ToJson() };

        _published.Setup(p => p.FindByPackageAsync(SpaceId, "Acme.Web", It.IsAny<CancellationToken>())).ReturnsAsync(project);

        if (state == ProjectState.ChangedPlanWithARelease) ReleaseExists();
    }

    private void GivenRefusal(Refusal refusal)
    {
        var denied = new PermissionDeniedException(Permission.ProcessEdit, "out of scope");

        switch (refusal)
        {
            case Refusal.NameTaken: _published.Setup(p => p.ProjectNameExistsAsync(SpaceId, "Acme.Web", It.IsAny<CancellationToken>())).ReturnsAsync(true); break;
            case Refusal.ExistingProjectOutOfScope: GivenProject(ProjectState.SamePlan, Plan()); _scopeGuard.Setup(g => g.EnsureAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<ResourceScopeTarget>>(), It.IsAny<CancellationToken>())).Throws(denied); break;
            case Refusal.DefaultGroupOutOfScope: _scopeGuard.Setup(g => g.EnsureAsync(It.IsAny<IReadOnlyCollection<ResourceScopeTarget>>(), It.IsAny<CancellationToken>())).Throws(denied); break;
            case Refusal.NoLifecycle: _published.Setup(p => p.FirstLifecycleIdAsync(SpaceId, EnvironmentId, It.IsAny<CancellationToken>())).ReturnsAsync((int?)null); break;
            case Refusal.RoleNoStepTargets: GivenProject(ProjectState.SamePlan, Plan()); ProcessHas([Step(1, 1)], Owned(1), Roles(1, "api")); break;
        }
    }

    private void NothingWasWritten()
    {
        _projects.Verify(p => p.CreatePublishedProjectAsync(It.IsAny<CreateProjectCommand>(), It.IsAny<CancellationToken>()), Times.Never);
        _projectData.Verify(d => d.UpdateProjectAsync(It.IsAny<ProjectEntity>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _steps.VerifyNoOtherCalls();
        _stepData.Verify(d => d.DeleteDeploymentStepsAsync(It.IsAny<List<DeploymentStep>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _published.Verify(p => p.UpsertEnvironmentVariableAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
