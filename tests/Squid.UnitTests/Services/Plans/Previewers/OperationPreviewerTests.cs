using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Previewers;
using Squid.Core.Services.Plans.Previewers.Deployments;
using Squid.Core.Services.Plans.Previewers.Projects;
using Squid.Core.Services.Plans.Previewers.Variables;
using Squid.Core.Services.ProjectTriggers;
using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Attributes;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Enums;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.Plans;
using Squid.Message.Models.ProjectTriggers;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.UnitTests.Services.Plans.Previewers;

/// <summary>
/// The pure parts of rich previews: blocker codes of a deployment preview, the environments a variable's scopes and an operation's targets
/// touch, the blocker of a failed previewer, and the pinned codes. The guard that every environment reference of a previewed command is
/// reported runs through the real plan service in the integration tier.
/// </summary>
public class OperationPreviewerTests
{
    // ── Deployment blockers ─────────────────────────────────────────────────

    public enum ReasonKind { ReleaseMissing, EnvironmentMissing, LifecycleRefusal, Other }

    [Theory]
    [InlineData(ReasonKind.ReleaseMissing, "ReleaseNotFound")]
    [InlineData(ReasonKind.EnvironmentMissing, "EnvironmentNotFound")]
    [InlineData(ReasonKind.LifecycleRefusal, "EnvironmentNotAllowedByLifecycle")]
    [InlineData(ReasonKind.Other, "DeploymentBlocked")]
    public void EachBlockingReasonOfADeploymentPreview_IsABlockerUnderAStableCode(ReasonKind kind, string code)
    {
        var command = new CreateDeploymentCommand { ReleaseId = 41, EnvironmentId = 42 };
        var result = new DeploymentPreviewResult { LifecycleId = 7, AllowedEnvironmentIds = [1, 2], BlockingReasons = [Reason(kind)] };

        var blocker = CreateDeploymentPreviewer.BlockersOf(command, result).ShouldHaveSingleItem();

        (blocker.Code, blocker.Message).ShouldBe((code, Reason(kind)));
    }

    [Fact]
    public void TheReasonsThePreviewWrites_KeepTheirWording()
    {
        // The deployments/preview endpoint answers these texts; the plan previewer recognises them by the same builders.
        DeploymentPreviewReasons.ReleaseNotFound(41).ShouldBe("Release 41 not found.");
        DeploymentPreviewReasons.EnvironmentNotFound(42).ShouldBe("Environment 42 not found.");
        DeploymentPreviewReasons.EnvironmentNotAllowed(42, 7, [1, 2]).ShouldBe("Environment 42 is not allowed by lifecycle 7 progression. Allowed: 1, 2.");
        DeploymentPreviewReasons.EnvironmentNotAllowed(42, 7, []).ShouldBe("Environment 42 is not allowed by lifecycle 7 progression. Allowed: <none>.");
    }

    private static string Reason(ReasonKind kind) => kind switch
    {
        ReasonKind.ReleaseMissing => DeploymentPreviewReasons.ReleaseNotFound(41),
        ReasonKind.EnvironmentMissing => DeploymentPreviewReasons.EnvironmentNotFound(42),
        ReasonKind.LifecycleRefusal => DeploymentPreviewReasons.EnvironmentNotAllowed(42, 7, [1, 2]),
        _ => "2 deployment target(s) are unavailable"
    };

    [Fact]
    public async Task GitTriggerPreviewShowsTheCompleteRepositoryEvenAtTheUrlLimit()
    {
        var url = "https://example.com/".PadRight(2044, 'a') + ".git";
        var config = System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 1, channelId = 2, repositories = new[] { new { url, branch = "release" } }
        });
        var definition = new ProjectTriggerDefinition(7, 3, ProjectTriggerTypes.GitRepository, ProjectTriggerActions.CreateRelease, config);
        var command = new CreateProjectTriggerCommand { ProjectId = 7, Name = "Git" };
        var triggers = new Mock<IProjectTriggerManagementService>();
        triggers.Setup(t => t.ValidateCreateAsync(command, default)).ReturnsAsync((definition, new TriggerResourceScope(ChannelId: 2)));
        var preview = new PlanOperationPreviewDto();

        await new CreateProjectTriggerPreviewer(triggers.Object, Mock.Of<IRepository>()).PreviewAsync(command, preview, default);

        preview.Details.Select(PersonText.Detail).ShouldContain(line => line.Contains(url));
    }

    // ── Environments touched ────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AutoDeploy_WildcardReachesProtectedEnvironmentsOnlyInTheProjectSpace(bool wildcard)
    {
        var command = new CreateProjectTriggerCommand { ProjectId = 7, Name = "Auto deploy" };
        var definition = new ProjectTriggerDefinition(7, 3, ProjectTriggerTypes.DeploymentTarget, ProjectTriggerActions.AutoDeploy, "{}");
        var resources = new TriggerResourceScope(DestinationEnvironmentIds: wildcard ? [] : [1], AllDestinationEnvironments: wildcard);
        var triggers = new Mock<IProjectTriggerManagementService>();
        triggers.Setup(t => t.ValidateCreateAsync(command, CancellationToken.None)).ReturnsAsync((definition, resources));

        DeploymentEnvironment[] environments =
        [
            new() { Id = 1, SpaceId = 3 },
            new() { Id = 2, SpaceId = 3, IsProtected = true },
            new() { Id = 3, SpaceId = 4, IsProtected = true }
        ];
        var repository = new Mock<IRepository>(MockBehavior.Strict);
        repository.Setup(r => r.QueryNoTracking<DeploymentEnvironment>(It.IsAny<Expression<Func<DeploymentEnvironment, bool>>>()))
            .Returns((Expression<Func<DeploymentEnvironment, bool>> predicate) => environments.AsQueryable().Where(predicate).BuildMock());

        var previewer = new CreateProjectTriggerPreviewer(triggers.Object, repository.Object);
        var touched = await previewer.PreviewAsync(command, new PlanOperationPreviewDto(), CancellationToken.None);

        touched.ShouldBe(wildcard ? new[] { 1, 2 } : new[] { 1 }, ignoreOrder: true);
    }

    [Fact]
    public void TheEnvironmentsOfVariables_AreTheirEnvironmentScopesById_ReadAsTheScopeMatcherReadsThem()
    {
        var variables = new List<VariableModel>
        {
            new() { Scopes = [new() { ScopeType = VariableScopeType.Environment, ScopeValue = "5" }, new() { ScopeType = VariableScopeType.Machine, ScopeValue = "6" }] },
            new() { Scopes = [new() { ScopeType = VariableScopeType.Environment, ScopeValue = "07" }, new() { ScopeType = VariableScopeType.Environment, ScopeValue = "Production" }, new() { ScopeType = VariableScopeType.Role, ScopeValue = "8" }] },
            new() { Scopes = null }
        };

        VariableScopeEnvironments.IdsOf(variables).ShouldBe([5]);
    }

    [Fact]
    public void TheTargetsOfAnOperation_GiveTheResourcesItNames_TheEnvironmentsTheySitIn_AndTheSpacesToLookThemUpIn()
    {
        var targets = new List<PlanTargetDto>
        {
            new() { Kind = ResourceKind.Environment, Id = 3, Found = true, SpaceId = 1 },
            new() { Kind = ResourceKind.Machine, Id = 9, Found = true, SpaceId = 1, Placements = [new ResourceScopeTarget(EnvironmentId: 4), new ResourceScopeTarget(ProjectId: 2)] },
            new() { Kind = ResourceKind.Environment, Id = 5, Found = true, SpaceId = 2 },
            new() { Kind = ResourceKind.Machine, Id = 10, Found = true, SpaceId = 2, Placements = [new ResourceScopeTarget(EnvironmentId: 6)] },
            new() { Kind = ResourceKind.Environment, Id = 7, Found = false }
        };

        // Every found target counts, whatever space the caller named: the lookup is then limited to the spaces the targets are in.
        ProtectedEnvironmentReasons.PlacementsOf(targets).ShouldBe([4, 6], ignoreOrder: true);
        ProtectedEnvironmentReasons.ReferencesOf(new object(), targets).ShouldBe([(ResourceKind.Environment, 3), (ResourceKind.Machine, 9), (ResourceKind.Environment, 5), (ResourceKind.Machine, 10)], ignoreOrder: true);
        ProtectedEnvironmentReasons.SpacesOf(targets).Distinct().ShouldBe([1, 2], ignoreOrder: true);
    }

    // ── Seam ────────────────────────────────────────────────────────────────

    [Fact]
    public void APreviewerThatFails_BlocksItsOperation_WithoutTellingWhy()
    {
        var blocker = PlanIssues.PreviewFailed("CreateDeploymentCommand");

        blocker.Code.ShouldBe("PreviewFailed");
        blocker.Message.ShouldContain("CreateDeploymentCommand");
        blocker.ErrorKind.ShouldBeNull();
    }

    [Fact]
    public void ThePreviewedCommands_HaveOnePreviewerEach()
    {
        var messageTypes = PreviewerMessageTypes().ToList();

        messageTypes.ShouldBe([typeof(CreateDeploymentCommand), typeof(CreateVariableSetCommand), typeof(UpdateVariableSetCommand), typeof(DeleteVariableSetCommand), typeof(Squid.Message.Commands.Deployments.Process.Step.UpdateDeploymentStepCommand), typeof(Squid.Message.Commands.Publishing.PublishPackageCommand), typeof(Squid.Message.Commands.Deployments.Release.CreateReleaseCommand), typeof(Squid.Message.Commands.Deployments.ExternalFeed.UpdateExternalFeedCommand), typeof(Squid.Message.Commands.Deployments.Project.CreateProjectCommand), typeof(Squid.Message.Commands.Deployments.Project.UpdateProjectCommand), typeof(Squid.Message.Commands.Deployments.Channel.CreateChannelCommand), typeof(Squid.Message.Commands.Deployments.Channel.UpdateChannelCommand), typeof(CreateProjectTriggerCommand)], ignoreOrder: true);
        messageTypes.Distinct().Count().ShouldBe(messageTypes.Count, "a command has one previewer; the plan service looks it up by message type");
    }

    public static IEnumerable<Type> PreviewerMessageTypes() => typeof(IOperationPreviewer).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IOperationPreviewer).IsAssignableFrom(t)).Select(t => ((IOperationPreviewer)RuntimeHelpers.GetUninitializedObject(t)).MessageType);

    [Fact]
    public void NewCodes_ArePinned()
    {
        // Clients branch on these codes: renaming one is a breaking change of the plan response.
        new[] { PlanIssueCodes.ReleaseNotFound, PlanIssueCodes.EnvironmentNotFound, PlanIssueCodes.EnvironmentNotAllowedByLifecycle, PlanIssueCodes.DeploymentBlocked, PlanIssueCodes.PreviewFailed, PlanRiskReasonDto.ProtectedEnvironment, PlanIssueCodes.PackageNotFound, PlanIssueCodes.RecipeUnknown, PlanIssueCodes.NoRecipeFits, PlanIssueCodes.InputInvalid, PlanIssueCodes.TargetRolesConflict, PlanIssueCodes.BuiltInFeedNotFound, PlanIssueCodes.ReleaseVersionRequired, PlanIssueCodes.ReleaseVersionExists, PlanIssueCodes.PackageVersionNotFound, PlanIssueCodes.FeedUnreachable, PlanIssueCodes.ChannelRuleViolation, PlanIssueCodes.RecipeTargetMismatch, PlanIssueCodes.PromptedVariableMissing }
            .ShouldBe(["ReleaseNotFound", "EnvironmentNotFound", "EnvironmentNotAllowedByLifecycle", "DeploymentBlocked", "PreviewFailed", "ProtectedEnvironment", "PackageNotFound", "RecipeUnknown", "NoRecipeFits", "InputInvalid", "TargetRolesConflict", "BuiltInFeedNotFound", "ReleaseVersionRequired", "ReleaseVersionExists", "PackageVersionNotFound", "FeedUnreachable", "ChannelRuleViolation", "RecipeTargetMismatch", "PromptedVariableMissing"]);
        ((int)PreviewCompleteness.Generic, (int)PreviewCompleteness.Rich).ShouldBe((1, 2));
        new PlanOperationPreviewDto().Completeness.ShouldBe(PreviewCompleteness.Generic);
    }

    [Theory]
    [InlineData(typeof(VariableModel))]
    [InlineData(typeof(VariableDto))]
    public void AVariablesValue_IsASecretWhenItIsSensitive(Type type)
    {
        type.GetProperty("Value")!.GetCustomAttribute<SecretWhenAttribute>()!.FlagProperty.ShouldBe("IsSensitive");
    }
}
