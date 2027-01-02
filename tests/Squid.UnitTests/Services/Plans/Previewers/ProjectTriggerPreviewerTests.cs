using System.Linq;
using System.Text.Json;
using FluentValidation;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Previewers.ProjectTriggers;
using Squid.Core.Services.ProjectTriggers;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.DeploymentTargets;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Core.Services.ProjectTriggers.Scheduled;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Plans;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.UnitTests.Services.Plans.Previewers;

public class ProjectTriggerPreviewerTests
{
    private readonly Mock<IProjectTriggerDataProvider> _data = new();
    private readonly Mock<IProjectTriggerAccess> _access = new();
    private readonly Mock<ITriggerActionDataProvider> _actionData = new();
    private readonly Mock<IAuthorizationService> _authorization = new();
    private readonly Mock<IProjectAccessReader> _projectAccess = new();
    private readonly Mock<ICurrentUser> _user = new();
    private readonly Project _project = new() { Id = 41, SpaceId = 1, Name = "Web App" };

    public ProjectTriggerPreviewerTests()
    {
        _user.SetupGet(u => u.Id).Returns(7);
        _user.SetupGet(u => u.IsInternal).Returns(false);

        _authorization.Setup(a => a.GetScopeGrantsAsync(It.IsAny<ResourceScopeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([RoleScopeGrant.Unrestricted]);
        _projectAccess.Setup(a => a.GetLevelsAsync(It.IsAny<IReadOnlyList<PermissionGrants>>(), It.IsAny<IReadOnlyCollection<ResourceScopeTarget>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProjectAccessLevels.AllFollowSpace);

        _access.Setup(a => a.EnsureProjectAsync(7, 41, null, Permission.ProjectEdit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_project);
        _access.Setup(a => a.EnsureActionAsync(7, It.IsAny<ProjectTriggerDefinition>(), It.IsAny<TriggerResourceScope>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _data.Setup(d => d.GetChannelNameAsync(5, 41, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync("Default");
        _data.Setup(d => d.GetEnvironmentNamesAsync(It.IsAny<IReadOnlyCollection<int>>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<int, string> { [10] = "Staging", [20] = "Production" });
        _data.Setup(d => d.GetSpaceEnvironmentIdsAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([10, 20, 30]);

        _actionData.Setup(a => a.IsFirstPhaseEnvironmentAsync(1, 41, 5, 10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    [Fact]
    public async Task CreateScheduledTrigger_PopulatesRichPreviewDetailsAndTouchedEnvironments()
    {
        var command = new CreateProjectTriggerCommand
        {
            ProjectId = 41,
            Name = "Nightly\nPromote",
            TriggerType = ProjectTriggerTypes.Scheduled,
            ActionType = ProjectTriggerActions.DeployLatestRelease,
            Configuration = JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                channelId = 5,
                sourceEnvironmentId = 10,
                destinationEnvironmentId = 20,
                shouldRedeploy = false,
                timeZoneId = "UTC",
                schedule = new { type = "Daily", daysOfWeek = new[] { "Monday", "Wednesday" }, interval = "Once", startTime = "09:00" }
            })
        };

        var preview = new PlanOperationPreviewDto();
        var touched = await new CreateProjectTriggerPreviewer(BuildService()).PreviewAsync(command, preview, CancellationToken.None);

        touched.ShouldBe([10, 20]);
        preview.Blockers.ShouldBeEmpty();
        preview.Rich.ShouldNotBeNull();
        preview.Rich.Value.GetProperty("scheduleSummary").GetString().ShouldBe("Every Monday, Wednesday at 09:00");
        preview.Details.ShouldContain(d => d.Contains("Create scheduled deployment") && d.Contains("Nightly\\u000APromote") && d.Contains("Web App"));
        preview.Details.ShouldContain(d => d.Contains("What it will do: Promote the latest successful release") && d.Contains("Staging") && d.Contains("Production"));
        preview.Details.ShouldContain(d => d.Contains("Schedule: Every Monday, Wednesday at 09:00 (UTC)") && d.Contains("next run:"));
        preview.Details.ShouldContain(d => d == "Redeploy if already deployed: No");
        preview.Details.ShouldAllBe(d => !d.Contains("DeployLatestRelease") && !d.Contains("MachineFoundHealthy"));
    }

    [Fact]
    public async Task CreateUnscopedAutoDeployTrigger_ReportsAllSpaceEnvironmentsAndDefaults()
    {
        var command = new CreateProjectTriggerCommand
        {
            ProjectId = 41,
            Name = "Auto deploy all",
            TriggerType = ProjectTriggerTypes.DeploymentTarget,
            ActionType = ProjectTriggerActions.AutoDeploy,
            Configuration = JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                tags = new[] { "web" }
            })
        };

        var preview = new PlanOperationPreviewDto();
        var touched = await new CreateProjectTriggerPreviewer(BuildService()).PreviewAsync(command, preview, CancellationToken.None);

        touched.ShouldBe([10, 20, 30]);
        preview.Rich.Value.GetProperty("allDestinationEnvironments").GetBoolean().ShouldBeTrue();
        preview.Details.ShouldContain(d => d.StartsWith("Create auto-deploy trigger \"Auto deploy all\""));
        preview.Details.ShouldContain(d => d.Contains("all authorized environments in space") && d.Contains("target enabled") && d.Contains("target healthy"));
        preview.Details.ShouldContain("Target tags: web");
        preview.Details.ShouldAllBe(d => !d.Contains("MachineEnabled") && !d.Contains("MachineFoundHealthy"));
    }

    [Fact]
    public async Task UpdateTrigger_UnionsStoredAndProposedEnvironments_ProducesHumanChanges_AndStampsTriggerRevision()
    {
        var storedConfig = JsonSerializer.Serialize(new { schemaVersion = 1, environmentIds = new[] { 10 }, tags = new[] { "web" } });
        var trigger = new ProjectTrigger
        {
            Id = 9,
            ProjectId = 41,
            SpaceId = 1,
            Revision = 3,
            Name = "Auto",
            TriggerType = ProjectTriggerTypes.DeploymentTarget,
            ActionType = ProjectTriggerActions.AutoDeploy,
            ConfigurationJson = storedConfig
        };
        _data.Setup(d => d.GetNoTrackingAsync(_project, 9, It.IsAny<CancellationToken>())).ReturnsAsync(trigger);

        var command = new UpdateProjectTriggerCommand
        {
            ProjectId = 41,
            TriggerId = 9,
            ExpectedRevision = 3,
            Name = "Auto v2",
            TriggerType = ProjectTriggerTypes.DeploymentTarget,
            ActionType = ProjectTriggerActions.AutoDeploy,
            Configuration = JsonSerializer.SerializeToElement(new { schemaVersion = 1, environmentIds = new[] { 20 }, tags = new[] { "api" }, shouldRedeploy = true })
        };

        var previewer = new UpdateProjectTriggerPreviewer(BuildService());
        var preview = new PlanOperationPreviewDto();
        var touched = await previewer.PreviewAsync(command, preview, CancellationToken.None);
        var stamp1 = await previewer.StampAsync(command, [], CancellationToken.None);

        touched.ShouldBe([10, 20]);
        preview.Details.ShouldContain(d => d.StartsWith("Update auto-deploy trigger \"Auto v2\" (#9, rev 3)"));
        preview.Details.ShouldContain("Change — Name: Auto -> Auto v2");
        preview.Details.ShouldContain("Change — Destination environments: \"Staging\" (#10) -> \"Production\" (#20)");
        preview.Details.ShouldContain("Change — Target tags: web -> api");
        preview.Details.ShouldContain("Change — Redeploy if already deployed: No -> Yes");
        preview.Details.ShouldAllBe(d => !d.Contains("…"), "normal trigger change lines must not be truncated");

        trigger.Revision = 4;
        var stamp2 = await new UpdateProjectTriggerPreviewer(BuildService()).StampAsync(command, [], CancellationToken.None);

        stamp2.ShouldNotBe(stamp1);
        stamp2.ShouldStartWith("refused:Conflict:");
    }

    [Fact]
    public async Task EnableDisableDelete_PreviewCorrectly_AndMapRefusalsToStableCodes()
    {
        var trigger = new ProjectTrigger
        {
            Id = 9,
            ProjectId = 41,
            SpaceId = 1,
            Revision = 2,
            IsDisabled = true,
            Name = "Nightly",
            TriggerType = ProjectTriggerTypes.Scheduled,
            ActionType = ProjectTriggerActions.DeployNewRelease,
            ConfigurationJson = JsonSerializer.Serialize(new { schemaVersion = 1, channelId = 5, destinationEnvironmentId = 10, timeZoneId = "UTC", schedule = new { type = "CronExpression", expression = "0 0 1 * * *" } })
        };
        _data.Setup(d => d.GetNoTrackingAsync(_project, 9, It.IsAny<CancellationToken>())).ReturnsAsync(trigger);

        var enablePreview = new PlanOperationPreviewDto();
        var enableTouched = await new EnableProjectTriggerPreviewer(BuildService()).PreviewAsync(new EnableProjectTriggerCommand { ProjectId = 41, TriggerId = 9, ExpectedRevision = 2 }, enablePreview, CancellationToken.None);
        enableTouched.ShouldBe([10]);
        enablePreview.Rich.Value.GetProperty("alreadyInTargetState").GetBoolean().ShouldBeFalse();

        var disablePreview = new PlanOperationPreviewDto();
        await new DisableProjectTriggerPreviewer(BuildService()).PreviewAsync(new DisableProjectTriggerCommand { ProjectId = 41, TriggerId = 9, ExpectedRevision = 2 }, disablePreview, CancellationToken.None);
        disablePreview.Rich.Value.GetProperty("alreadyInTargetState").GetBoolean().ShouldBeTrue();
        disablePreview.Rich.Value.TryGetProperty("nextDueAt", out _).ShouldBeFalse();
        disablePreview.Details.ShouldContain(d => d.Contains("already in target state"));
        disablePreview.Details.ShouldAllBe(d => !d.Contains("next run:"));

        var deletePreview = new PlanOperationPreviewDto();
        await new DeleteProjectTriggerPreviewer(BuildService()).PreviewAsync(new DeleteProjectTriggerCommand { ProjectId = 41, TriggerId = 9, ExpectedRevision = 2 }, deletePreview, CancellationToken.None);
        deletePreview.Rich.Value.TryGetProperty("nextDueAt", out _).ShouldBeFalse();
        deletePreview.Details.ShouldContain(d => d.StartsWith("Delete scheduled deployment \"Nightly\""));
        deletePreview.Details.ShouldAllBe(d => !d.Contains("next run:"));

        _data.Setup(d => d.GetNoTrackingAsync(_project, 99, It.IsAny<CancellationToken>())).ThrowsAsync(new ProjectTriggerNotFoundException());
        var notFoundPreview = new PlanOperationPreviewDto();
        await new DeleteProjectTriggerPreviewer(BuildService()).PreviewAsync(new DeleteProjectTriggerCommand { ProjectId = 41, TriggerId = 99, ExpectedRevision = 1 }, notFoundPreview, CancellationToken.None);
        notFoundPreview.Blockers.ShouldHaveSingleItem().Code.ShouldBe(PlanIssueCodes.NotFound);

        _access.Setup(a => a.EnsureActionAsync(7, It.IsAny<ProjectTriggerDefinition>(), It.IsAny<TriggerResourceScope>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PermissionDeniedException(Permission.DeploymentCreate, "denied"));
        var deniedPreview = new PlanOperationPreviewDto();
        await new CreateProjectTriggerPreviewer(BuildService()).PreviewAsync(new CreateProjectTriggerCommand
        {
            ProjectId = 41,
            Name = "Blocked",
            TriggerType = ProjectTriggerTypes.DeploymentTarget,
            ActionType = ProjectTriggerActions.AutoDeploy,
            Configuration = JsonSerializer.SerializeToElement(new { schemaVersion = 1, environmentIds = new[] { 10 } })
        }, deniedPreview, CancellationToken.None);
        deniedPreview.Blockers.ShouldHaveSingleItem().Code.ShouldBe(PlanIssueCodes.PermissionDenied);
    }

    [Fact]
    public async Task CreateScheduledTrigger_FormatsLocalTimeZone_OmitsNextRunWhenDisabled_AndSurfacesSpecificValidationReasons()
    {
        var enabledShanghai = new CreateProjectTriggerCommand
        {
            ProjectId = 41,
            Name = "Morning Deploy",
            IsDisabled = false,
            TriggerType = ProjectTriggerTypes.Scheduled,
            ActionType = ProjectTriggerActions.DeployLatestReleaseToEnvironment,
            Configuration = JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                channelId = 5,
                destinationEnvironmentId = 10,
                timeZoneId = "Asia/Shanghai",
                schedule = new { type = "Daily", daysOfWeek = new[] { "Monday" }, interval = "Once", startTime = "08:00" }
            })
        };

        var enabledPreview = new PlanOperationPreviewDto();
        await new CreateProjectTriggerPreviewer(BuildService()).PreviewAsync(enabledShanghai, enabledPreview, CancellationToken.None);
        enabledPreview.Details.ShouldContain(d => d.Contains("08:00:00 Asia/Shanghai") && d.Contains("00:00:00 UTC"));

        var disabledShanghai = new CreateProjectTriggerCommand
        {
            ProjectId = 41,
            Name = "Disabled Morning Deploy",
            IsDisabled = true,
            TriggerType = ProjectTriggerTypes.Scheduled,
            ActionType = ProjectTriggerActions.DeployLatestReleaseToEnvironment,
            Configuration = enabledShanghai.Configuration
        };

        var disabledPreview = new PlanOperationPreviewDto();
        await new CreateProjectTriggerPreviewer(BuildService()).PreviewAsync(disabledShanghai, disabledPreview, CancellationToken.None);
        disabledPreview.Rich.Value.TryGetProperty("nextDueAt", out _).ShouldBeFalse();
        disabledPreview.Details.ShouldAllBe(d => !d.Contains("next run:"));

        _actionData.Setup(a => a.IsFirstPhaseEnvironmentAsync(1, 41, 5, 20, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var nonFirstPhase = new CreateProjectTriggerCommand
        {
            ProjectId = 41,
            Name = "Bad Phase",
            TriggerType = ProjectTriggerTypes.Scheduled,
            ActionType = ProjectTriggerActions.DeployLatestReleaseToEnvironment,
            Configuration = JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                channelId = 5,
                destinationEnvironmentId = 20,
                timeZoneId = "Asia/Shanghai",
                schedule = new { type = "Daily", daysOfWeek = new[] { "Monday" }, interval = "Once", startTime = "08:00" }
            })
        };

        var badPreview = new PlanOperationPreviewDto();
        await new CreateProjectTriggerPreviewer(BuildService()).PreviewAsync(nonFirstPhase, badPreview, CancellationToken.None);
        var blocker = badPreview.Blockers.ShouldHaveSingleItem();
        blocker.Code.ShouldBe(PlanIssueCodes.ValidationFailed);
        blocker.Message.ShouldBe("Select an environment in the first phase of the channel lifecycle.");
    }

    [Fact]
    public async Task DeferredReferences_SkipStamping_AndAllowConfigurationRefsWithoutBlocking()
    {
        var command = new CreateProjectTriggerCommand
        {
            ProjectId = 41,
            Name = "Deferred Trigger",
            TriggerType = ProjectTriggerTypes.Scheduled,
            ActionType = ProjectTriggerActions.DeployNewRelease,
            Configuration = JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                channelId = 5,
                destinationEnvironmentId = (int?)null,
                timeZoneId = "UTC",
                schedule = new { type = "CronExpression", expression = "0 0 2 * * *" }
            })
        };

        var preview = new PlanOperationPreviewDto
        {
            Deferred = [new PlanIssueDto { Code = PlanIssueCodes.UnresolvedReference, Field = "/configuration/destinationEnvironmentId" }]
        };

        var previewer = new CreateProjectTriggerPreviewer(BuildService());
        var touched = await previewer.PreviewAsync(command, preview, CancellationToken.None);

        touched.ShouldBeEmpty();
        preview.Blockers.ShouldBeEmpty();
        preview.Details.ShouldContain(d => d.Contains("Deferred Trigger"));
        preview.Details.ShouldContain(d => d.Contains("0 0 2 * * *"));
        preview.Details.ShouldContain(d => d.Contains("validated when the plan is applied"));

        var configRefStamp = await previewer.StampAsync(command, [new PlanReferenceSite("/configuration/destinationEnvironmentId", "env", "/id")], CancellationToken.None);
        var projectRefStamp = await previewer.StampAsync(command, [new PlanReferenceSite("/projectId", "proj", "/id")], CancellationToken.None);

        configRefStamp.ShouldBeNull();
        projectRefStamp.ShouldBeNull();
    }

    [Fact]
    public async Task DeferredProjectId_StillSurfacesConcreteProtectedEnvironmentAndDetails()
    {
        var command = new CreateProjectTriggerCommand
        {
            SpaceId = 1,
            ProjectId = 0,
            Name = "Auto deploy prod on ref project",
            TriggerType = ProjectTriggerTypes.DeploymentTarget,
            ActionType = ProjectTriggerActions.AutoDeploy,
            Configuration = JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                environmentIds = new[] { 20 },
                tags = new[] { "web" },
                shouldRedeploy = false
            })
        };

        var preview = new PlanOperationPreviewDto
        {
            Deferred = [new PlanIssueDto { Code = PlanIssueCodes.UnresolvedReference, Field = "/projectId" }]
        };

        var touched = await new CreateProjectTriggerPreviewer(BuildService()).PreviewAsync(command, preview, CancellationToken.None);

        touched.ShouldBe([20]);
        preview.Blockers.ShouldBeEmpty();
        preview.Details.ShouldContain(d => d.Contains("Auto deploy prod on ref project"));
        preview.Details.ShouldContain(d => d.Contains("Production"));
        preview.Details.ShouldContain(d => d.Contains("Target tags: web"));
        preview.Details.ShouldContain(d => d.Contains("validated when the plan is applied"));
    }

    [Fact]
    public async Task DeferredProjectId_HidesEnvironmentNameWhenCallerLacksEnvironmentView_WhileKeepingTouchedId()
    {
        _authorization.Setup(a => a.GetScopeGrantsAsync(
                It.Is<ResourceScopeRequest>(r => r.Permission == Permission.EnvironmentView), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var command = new CreateProjectTriggerCommand
        {
            SpaceId = 1,
            ProjectId = 0,
            Name = "Auto deploy secret env",
            TriggerType = ProjectTriggerTypes.DeploymentTarget,
            ActionType = ProjectTriggerActions.AutoDeploy,
            Configuration = JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                environmentIds = new[] { 20 },
                shouldRedeploy = false
            })
        };

        var preview = new PlanOperationPreviewDto
        {
            Deferred = [new PlanIssueDto { Code = PlanIssueCodes.UnresolvedReference, Field = "/projectId" }]
        };

        var touched = await new CreateProjectTriggerPreviewer(BuildService()).PreviewAsync(command, preview, CancellationToken.None);

        touched.ShouldBe([20]);
        preview.Details.ShouldAllBe(d => !d.Contains("Production"));
        preview.Details.ShouldContain(d => d.Contains("#20"));
    }

    [Fact]
    public void UpdatePreview_SplitsLongBeforeAndAfterSoNewValueIsNeverTruncatedAway()
    {
        var longBefore = new string('a', 380);
        var afterValue = "https://git.example.com/org/new-repo.git";
        var preview = new ProjectTriggerPreviewDto
        {
            Operation = "Update",
            ProjectId = 41,
            ProjectName = "Shop",
            TriggerId = 7,
            Revision = 2,
            Name = "Git Trigger",
            TriggerType = ProjectTriggerTypes.GitRepository,
            ActionType = ProjectTriggerActions.CreateRelease,
            Changes = [new ProjectTriggerPreviewChangeDto("Git repositories", longBefore, afterValue)]
        };

        var details = ProjectTriggerPreviewerBase<UpdateProjectTriggerCommand>.DetailsOf(preview).ToList();

        details.ShouldContain(d => d.Contains("Git repositories (before)") && d.Contains(longBefore));
        details.ShouldContain(d => d.Contains("Git repositories (after)") && d.Contains(afterValue));
    }

    [Fact]
    public async Task UnscopedAutoDeploy_OnlyReportsEnvironmentsCallerIsAuthorizedToAccess()
    {
        var stagingOnly = new RoleScopeGrant(ProjectIds: new HashSet<int>(), ProjectGroupIds: new HashSet<int>(), EnvironmentIds: new HashSet<int> { 10 });
        _authorization.Setup(a => a.GetScopeGrantsAsync(It.IsAny<ResourceScopeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([stagingOnly]);

        var command = new CreateProjectTriggerCommand
        {
            ProjectId = 41,
            Name = "Auto deploy staging only",
            TriggerType = ProjectTriggerTypes.DeploymentTarget,
            ActionType = ProjectTriggerActions.AutoDeploy,
            Configuration = JsonSerializer.SerializeToElement(new { schemaVersion = 1 })
        };

        var preview = new PlanOperationPreviewDto();
        var touched = await new CreateProjectTriggerPreviewer(BuildService()).PreviewAsync(command, preview, CancellationToken.None);

        touched.ShouldBe([10]);
    }

    [Fact]
    public async Task DisableAndDelete_FallBackToParsedScope_WhenLiveLifecycleRuleNoLongerMatches()
    {
        _actionData.Setup(a => a.IsFirstPhaseEnvironmentAsync(1, 41, 5, 20, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var trigger = new ProjectTrigger
        {
            Id = 12,
            ProjectId = 41,
            SpaceId = 1,
            Revision = 2,
            IsDisabled = false,
            Name = "Moved Phase Trigger",
            TriggerType = ProjectTriggerTypes.Scheduled,
            ActionType = ProjectTriggerActions.DeployLatestReleaseToEnvironment,
            ConfigurationJson = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                channelId = 5,
                destinationEnvironmentId = 20,
                timeZoneId = "UTC",
                schedule = new { type = "CronExpression", expression = "0 0 2 * * *" }
            })
        };
        _data.Setup(d => d.GetNoTrackingAsync(_project, 12, It.IsAny<CancellationToken>())).ReturnsAsync(trigger);

        var disableTouched = await new DisableProjectTriggerPreviewer(BuildService())
            .PreviewAsync(new DisableProjectTriggerCommand { ProjectId = 41, TriggerId = 12, ExpectedRevision = 2 }, new PlanOperationPreviewDto(), CancellationToken.None);
        var deleteTouched = await new DeleteProjectTriggerPreviewer(BuildService())
            .PreviewAsync(new DeleteProjectTriggerCommand { ProjectId = 41, TriggerId = 12, ExpectedRevision = 2 }, new PlanOperationPreviewDto(), CancellationToken.None);

        disableTouched.ShouldBe([20]);
        deleteTouched.ShouldBe([20]);
    }

    [Fact]
    public async Task UpdateTrigger_DetectsLongDescriptionChange_NormalizesShouldRedeploy_AndSurfacesRawJsonExecutionReset()
    {
        var prefix = new string('a', 130);
        var storedTrigger = new ProjectTrigger
        {
            Id = 15,
            ProjectId = 41,
            SpaceId = 1,
            Revision = 1,
            Name = "Promote",
            Description = prefix + "old",
            TriggerType = ProjectTriggerTypes.Scheduled,
            ActionType = ProjectTriggerActions.DeployLatestRelease,
            ConfigurationJson = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                channelId = 5,
                sourceEnvironmentId = 10,
                destinationEnvironmentId = 20,
                timeZoneId = "UTC",
                schedule = new { type = "Daily", daysOfWeek = new[] { "Monday" }, interval = "Once", startTime = "09:00" }
            })
        };
        _data.Setup(d => d.GetNoTrackingAsync(_project, 15, It.IsAny<CancellationToken>())).ReturnsAsync(storedTrigger);

        var updateDescAndRedeploy = new UpdateProjectTriggerCommand
        {
            ProjectId = 41,
            TriggerId = 15,
            ExpectedRevision = 1,
            Name = "Promote",
            Description = prefix + "new",
            TriggerType = ProjectTriggerTypes.Scheduled,
            ActionType = ProjectTriggerActions.DeployLatestRelease,
            Configuration = JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                channelId = 5,
                sourceEnvironmentId = 10,
                destinationEnvironmentId = 20,
                shouldRedeploy = false,
                timeZoneId = "UTC",
                schedule = new { type = "Daily", daysOfWeek = new[] { "Monday" }, interval = "Once", startTime = "09:00" }
            })
        };

        var preview1 = new PlanOperationPreviewDto();
        await new UpdateProjectTriggerPreviewer(BuildService()).PreviewAsync(updateDescAndRedeploy, preview1, CancellationToken.None);

        preview1.Details.ShouldContain(d => d.StartsWith("Change — Description:"));
        preview1.Details.ShouldAllBe(d => !d.Contains("(not applicable)"));

        var autoTrigger = new ProjectTrigger
        {
            Id = 16,
            ProjectId = 41,
            SpaceId = 1,
            Revision = 1,
            Name = "Auto",
            TriggerType = ProjectTriggerTypes.DeploymentTarget,
            ActionType = ProjectTriggerActions.AutoDeploy,
            ConfigurationJson = JsonSerializer.Serialize(new { schemaVersion = 1, environmentIds = new[] { 10 } })
        };
        _data.Setup(d => d.GetNoTrackingAsync(_project, 16, It.IsAny<CancellationToken>())).ReturnsAsync(autoTrigger);

        var explicitDefaults = new UpdateProjectTriggerCommand
        {
            ProjectId = 41,
            TriggerId = 16,
            ExpectedRevision = 1,
            Name = "Auto",
            TriggerType = ProjectTriggerTypes.DeploymentTarget,
            ActionType = ProjectTriggerActions.AutoDeploy,
            Configuration = JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                environmentIds = new[] { 10 },
                eventCategories = DeploymentTargetTriggerConfiguration.DefaultEventCategories
            })
        };

        var preview2 = new PlanOperationPreviewDto();
        await new UpdateProjectTriggerPreviewer(BuildService()).PreviewAsync(explicitDefaults, preview2, CancellationToken.None);

        preview2.Details.ShouldNotContain("No configuration changes (revision update only)");
        preview2.Details.ShouldContain(d => d.Contains("resets trigger state"));
    }

    [Fact]
    public async Task UpdatePreview_SurfacesGitRepositoryAndExternalFeedChanges_EvenWhenNameAlsoChanges()
    {
        var gitTrigger = new ProjectTrigger
        {
            Id = 20,
            ProjectId = 41,
            SpaceId = 1,
            Revision = 2,
            Name = "Old Git Name",
            TriggerType = ProjectTriggerTypes.GitRepository,
            ActionType = ProjectTriggerActions.CreateRelease,
            ConfigurationJson = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                channelId = 5,
                repositories = new[] { new { url = "https://example.com/team/app.git", branch = "main" } }
            })
        };
        _data.Setup(d => d.GetNoTrackingAsync(_project, 20, It.IsAny<CancellationToken>())).ReturnsAsync(gitTrigger);

        var gitUpdate = new UpdateProjectTriggerCommand
        {
            ProjectId = 41,
            TriggerId = 20,
            ExpectedRevision = 2,
            Name = "New Git Name",
            TriggerType = ProjectTriggerTypes.GitRepository,
            ActionType = ProjectTriggerActions.CreateRelease,
            Configuration = JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                channelId = 5,
                repositories = new[] { new { url = "https://example.com/other/repo.git", branch = "release" } }
            })
        };

        var gitPreview = new PlanOperationPreviewDto();
        await new UpdateProjectTriggerPreviewer(BuildService()).PreviewAsync(gitUpdate, gitPreview, CancellationToken.None);

        gitPreview.Details.ShouldContain(d => d.Contains("Name") && d.Contains("New Git Name"));
        gitPreview.Details.ShouldContain(d => d.Contains("Git repositories") && d.Contains("https://example.com/other/repo.git") && d.Contains("release"));

        var feedTrigger = new ProjectTrigger
        {
            Id = 21,
            ProjectId = 41,
            SpaceId = 1,
            Revision = 1,
            Name = "Old Feed Name",
            TriggerType = ProjectTriggerTypes.ExternalFeed,
            ActionType = ProjectTriggerActions.CreateRelease,
            ConfigurationJson = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                channelId = 5,
                sources = new[] { new { actionName = "Deploy", packageReferenceName = "web" } }
            })
        };
        _data.Setup(d => d.GetNoTrackingAsync(_project, 21, It.IsAny<CancellationToken>())).ReturnsAsync(feedTrigger);

        var disablePreview = new PlanOperationPreviewDto();
        await new DisableProjectTriggerPreviewer(BuildService()).PreviewAsync(
            new DisableProjectTriggerCommand { ProjectId = 41, TriggerId = 21, ExpectedRevision = 1 }, disablePreview, CancellationToken.None);

        disablePreview.Details.ShouldAllBe(d => !d.Contains("first poll establishes"));
    }

    private ProjectTriggerPreviewService BuildService()
    {
        var registry = new ProjectTriggerRegistry(
        [
            new ScheduledDeploymentTriggerHandler(_actionData.Object, Mock.Of<ITriggerDeploymentHistory>(), Mock.Of<ITriggerReleasePackageResolver>()),
            new DeploymentTargetTriggerHandler(Mock.Of<IProjectTriggerAccess>(), Mock.Of<ICurrentUser>(), Mock.Of<IDeploymentTargetAutoDeploy>()),
            new Squid.Core.Services.ProjectTriggers.ExternalFeed.ExternalFeedTriggerHandler(
                Mock.Of<ITriggerReleasePackageResolver>(),
                Mock.Of<Squid.Core.Services.Deployments.ExternalFeeds.IExternalFeedDataProvider>(),
                Mock.Of<Squid.Core.Services.Deployments.ExternalFeeds.IExternalFeedPackageVersionService>()),
            new Squid.Core.Services.ProjectTriggers.GitRepositories.GitRepositoryTriggerHandler(
                Mock.Of<Squid.Core.Services.ProjectTriggers.GitRepositories.IGitRepositoryClient>(),
                Mock.Of<ITriggerReleasePackageResolver>(),
                new Squid.Core.Settings.Git.GitSourceSetting())
        ]);

        return new ProjectTriggerPreviewService(_data.Object, _access.Object, registry, _authorization.Object, _projectAccess.Object, _user.Object);
    }
}
