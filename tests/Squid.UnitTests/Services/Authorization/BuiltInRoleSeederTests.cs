using System;
using System.Linq;
using Squid.Core.Services.DataSeeding;
using Squid.Message.Enums;

namespace Squid.UnitTests.Services.Authorization;

public class BuiltInRoleSeederTests
{
    [Fact]
    public void AllBuiltInRoles_HaveAtLeastOnePermission()
    {
        foreach (var role in BuiltInRoles.All)
        {
            role.Permissions.ShouldNotBeEmpty($"Role '{role.Name}' has no permissions");
        }
    }

    [Fact]
    public void SpaceOwner_ContainsAllSpaceLevelPermissions()
    {
        var allSpacePermissions = Enum.GetValues<Permission>().Where(p => p.CanApplyAtSpaceLevel()).ToList();

        foreach (var permission in allSpacePermissions)
        {
            BuiltInRoles.SpaceOwner.Permissions.ShouldContain(permission, $"SpaceOwner is missing {permission}");
        }
    }

    [Fact]
    public void SystemAdmin_ContainsAdministerSystem()
    {
        BuiltInRoles.SystemAdministrator.Permissions.ShouldContain(Permission.AdministerSystem);
    }

    [Fact]
    public void ProjectViewer_HasRunbookViewWithoutRunbookEdit()
    {
        BuiltInRoles.ProjectViewer.Permissions.ShouldContain(Permission.RunbookView);
        BuiltInRoles.ProjectViewer.Permissions.ShouldNotContain(Permission.RunbookEdit);
    }

    [Fact]
    public void ProjectDeployer_HasRunbookViewWithoutRunbookEdit()
    {
        BuiltInRoles.ProjectDeployer.Permissions.ShouldContain(Permission.RunbookView);
        BuiltInRoles.ProjectDeployer.Permissions.ShouldContain(Permission.RunbookRun);
        BuiltInRoles.ProjectDeployer.Permissions.ShouldNotContain(Permission.RunbookEdit);
    }

    [Fact]
    public void ProjectContributor_HasRunbookViewAndEdit()
    {
        BuiltInRoles.ProjectContributor.Permissions.ShouldContain(Permission.RunbookView);
        BuiltInRoles.ProjectContributor.Permissions.ShouldContain(Permission.RunbookEdit);
        BuiltInRoles.ProjectContributor.Permissions.ShouldContain(Permission.RunbookPublish);
        BuiltInRoles.ProjectContributor.Permissions.ShouldNotContain(Permission.RunbookRun);
        BuiltInRoles.ProjectContributor.Permissions.ShouldContain(Permission.ProcessView);
        BuiltInRoles.ProjectContributor.Permissions.ShouldContain(Permission.ProcessEdit);
    }

    [Fact]
    public void BuiltInRoles_NoDuplicatePermissions()
    {
        foreach (var role in BuiltInRoles.All)
        {
            var distinct = role.Permissions.Distinct().ToList();

            distinct.Count.ShouldBe(role.Permissions.Count, $"Role '{role.Name}' has duplicate permissions");
        }
    }

    [Fact]
    public void AllBuiltInRoles_HaveNameAndDescription()
    {
        foreach (var role in BuiltInRoles.All)
        {
            role.Name.ShouldNotBeNullOrWhiteSpace($"A built-in role has no name");
            role.Description.ShouldNotBeNullOrWhiteSpace($"Role '{role.Name}' has no description");
        }
    }

    // ─── AgentPublisher ────────────────────────────────────────────────────

    [Fact]
    public void AgentPublisher_GrantsExactlyThePublishingPermissions()
    {
        Permission[] expected = [Permission.FeedView, Permission.FeedEdit, Permission.ProjectView, Permission.ProjectCreate, Permission.ProcessView, Permission.ProcessEdit, Permission.VariableView, Permission.ReleaseView, Permission.ReleaseCreate, Permission.ReleaseEdit, Permission.DeploymentView, Permission.DeploymentCreate, Permission.EnvironmentView, Permission.MachineView, Permission.LifecycleView, Permission.TaskView];

        BuiltInRoles.AgentPublisher.Name.ShouldBe("Agent Publisher");
        BuiltInRoles.AgentPublisher.Permissions.OrderBy(p => p).ShouldBe(expected.OrderBy(p => p), customMessage: "a publishing service account's blast radius: widen it deliberately, never by accident");
        BuiltInRoles.AgentPublisher.IsReservedForSystem.ShouldBeFalse("operators assign it to the service accounts they create");
        BuiltInRoles.All.ShouldContain(BuiltInRoles.AgentPublisher);
    }

    [Fact]
    public void AgentPublisher_IsASpaceRole_ThatCanNeitherDeleteNorAdminister()
    {
        BuiltInRoles.AgentPublisher.Permissions.ShouldAllBe(p => p.CanApplyAtSpaceLevel());
        BuiltInRoles.AgentPublisher.Permissions.Select(p => p.ToString()).ShouldNotContain(n => n.EndsWith("Delete"));
    }

    [Fact]
    public void ProjectOwner_HoldsEverythingOfAProject_AndOnlySeesWhatItUses()
    {
        Permission[] ofTheProject = [Permission.ProjectView, Permission.ProjectEdit, Permission.ProjectDelete, Permission.ProjectAccessEdit, Permission.ProcessView, Permission.ProcessEdit, Permission.RunbookView, Permission.RunbookEdit, Permission.RunbookPublish, Permission.RunbookRun, Permission.VariableView, Permission.VariableEdit, Permission.ChannelView, Permission.ChannelCreate, Permission.ChannelEdit, Permission.ChannelDelete, Permission.ReleaseView, Permission.ReleaseCreate, Permission.ReleaseEdit, Permission.ReleaseDelete, Permission.DeploymentView, Permission.DeploymentCreate, Permission.DeploymentDelete, Permission.TaskView, Permission.TaskCreate, Permission.TaskCancel, Permission.InterruptionView, Permission.InterruptionSubmit];
        Permission[] usedByIt = [Permission.EnvironmentView, Permission.MachineView, Permission.FeedView, Permission.LifecycleView];

        BuiltInRoles.ProjectOwner.Permissions.ShouldBe([.. ofTheProject, .. usedByIt], ignoreOrder: true);
    }

    [Fact]
    public void ProjectPublisher_IsProjectDeployerWithoutAccounts_AndSomethingAProjectOwnerMayGive()
    {
        Permission[] expected = [Permission.ProjectView, Permission.ProcessView, Permission.ReleaseView, Permission.RunbookView, Permission.RunbookRun, Permission.DeploymentView, Permission.DeploymentCreate, Permission.EnvironmentView, Permission.MachineView, Permission.VariableView, Permission.FeedView, Permission.LifecycleView, Permission.ChannelView, Permission.TaskView, Permission.TaskCreate, Permission.TaskCancel, Permission.InterruptionView, Permission.InterruptionSubmit];

        BuiltInRoles.ProjectPublisher.Permissions.ShouldBe(expected, ignoreOrder: true);
        BuiltInRoles.ProjectDeployer.Permissions.ShouldBe([.. expected, Permission.AccountView], ignoreOrder: true);
        expected.ShouldBeSubsetOf(BuiltInRoles.ProjectOwner.Permissions, "nobody gives more than they hold");
        BuiltInRoles.ProjectPublisher.Description.ShouldContain("deploy releases that exist");
    }

    [Fact]
    public void DecidingWhoGetsIntoAProject_IsForSpaceOwnersAndProjectOwners()
    {
        Permission.ProjectAccessEdit.GetScope().ShouldBe(PermissionScope.SpaceOnly);
        BuiltInRoles.All.Where(r => r.Permissions.Contains(Permission.ProjectAccessEdit)).Select(r => r.Name).ShouldBe(["Space Owner", "Project Owner"]);
    }

    [Fact]
    public void BuiltInRoles_ArePinnedByName()
    {
        BuiltInRoles.All.Select(r => r.Name).ShouldBe(["System Administrator", "Space Owner", "Project Deployer", "Project Contributor", "Project Viewer", "Environment Manager", "System Service Account", "Agent Publisher", "Project Owner", "Project Publisher"], customMessage: "every name here is seeded on every installation and offered in 403 hints");
    }

    // ─── SystemServiceAccount ──────────────────────────────────────────────
    // Reserved role used by the InternalUser bootstrap key (Tentacle install
    // scripts). Pinned narrowly: MachineView + MachineCreate + MachineEdit
    // only. No MachineDelete, no account / env / task. Any drift here directly
    // affects bootstrap-key blast radius -- it MUST stay least-privilege.

    [Fact]
    public void SystemServiceAccount_HasExactlyThreeMachinePermissions()
    {
        BuiltInRoles.SystemServiceAccount.Permissions.Count.ShouldBe(3,
            customMessage: "SystemServiceAccount is the bootstrap-key role -- it must stay narrow. " +
                          "Any expansion increases blast radius if the shared bootstrap key leaks.");

        BuiltInRoles.SystemServiceAccount.Permissions.ShouldContain(Permission.MachineView);
        BuiltInRoles.SystemServiceAccount.Permissions.ShouldContain(Permission.MachineCreate);
        BuiltInRoles.SystemServiceAccount.Permissions.ShouldContain(Permission.MachineEdit);
    }

    [Fact]
    public void SystemServiceAccount_DoesNotGrantMachineDelete()
    {
        BuiltInRoles.SystemServiceAccount.Permissions.ShouldNotContain(Permission.MachineDelete,
            customMessage: "Bootstrap key MUST NOT be able to delete machines. " +
                          "Octopus's registration-token equivalent also withholds Delete.");
    }

    [Fact]
    public void SystemServiceAccount_DoesNotGrantDeploymentOrAccountOrEnvironmentPermissions()
    {
        var forbidden = new[]
        {
            Permission.DeploymentCreate, Permission.DeploymentView,
            Permission.AccountCreate, Permission.AccountView,
            Permission.EnvironmentCreate, Permission.EnvironmentView,
            Permission.TaskCreate, Permission.TaskCancel,
        };

        foreach (var permission in forbidden)
        {
            BuiltInRoles.SystemServiceAccount.Permissions.ShouldNotContain(permission,
                customMessage: $"SystemServiceAccount must NOT grant {permission}. " +
                              $"Bootstrap key is single-purpose (machine register) -- adding permissions " +
                              $"expands what a leaked key can do.");
        }
    }

    [Fact]
    public void SystemServiceAccount_NameAndDescriptionFlagItAsReserved()
    {
        // Operator-facing warning: don't assign to humans. Pinned so a future
        // rename doesn't accidentally drop the warning from the description.
        BuiltInRoles.SystemServiceAccount.Name.ShouldBe("System Service Account");
        BuiltInRoles.SystemServiceAccount.Description.ShouldContain("Do NOT assign to human users",
            customMessage: "Description must explicitly warn against assigning to humans.");
    }
}
