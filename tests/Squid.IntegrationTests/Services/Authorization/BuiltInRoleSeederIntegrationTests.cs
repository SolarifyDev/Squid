using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.Message.Constants;

namespace Squid.IntegrationTests.Services.Authorization;

public class BuiltInRoleSeederIntegrationTests : IntegrationTestBase<BuiltInRoleSeederIntegrationTests>
{
    public BuiltInRoleSeederIntegrationTests()
        : base("BuiltInRoleSeeder", "squid_it_builtin_role_seeder")
    {
    }

    [Fact]
    public void DataSeederRunner_RegisteredAsStartable()
    {
        var startables = CurrentScope.Resolve<IEnumerable<IStartable>>();

        startables.OfType<DataSeederRunner>().ShouldNotBeEmpty("DataSeederRunner must be registered as IStartable in the DI container");
    }

    [Fact]
    public void AllDataSeeders_RegisteredInCorrectOrder()
    {
        var seeders = CurrentScope.Resolve<IEnumerable<IDataSeeder>>().OrderBy(s => s.Order).ToList();

        seeders.Count.ShouldBeGreaterThanOrEqualTo(7);
        seeders[0].Order.ShouldBe(100);    // BuiltInRoleSeeder
        seeders[1].Order.ShouldBe(200);    // BuiltInTeamSeeder
        seeders[2].Order.ShouldBe(300);    // AdminUserSeeder
        seeders[3].Order.ShouldBe(350);    // InternalUserSeeder
        seeders[4].Order.ShouldBe(400);    // DefaultSpaceSeeder
        seeders[5].Order.ShouldBe(450);    // BuiltInFeedSeeder
        seeders[6].Order.ShouldBe(500);    // DefaultMachinePolicySeeder
    }

    [Fact]
    public async Task SeedRoles_CreatesAllBuiltInRoles()
    {
        await RunDataSeeders().ConfigureAwait(false);

        await Run<IUserRoleDataProvider>(async provider =>
        {
            var roles = await provider.GetAllAsync().ConfigureAwait(false);
            roles.Count.ShouldBeGreaterThanOrEqualTo(BuiltInRoles.All.Count);

            foreach (var definition in BuiltInRoles.All)
            {
                var role = await provider.GetByNameAsync(definition.Name).ConfigureAwait(false);
                role.ShouldNotBeNull($"Built-in role '{definition.Name}' should exist");
                role.IsBuiltIn.ShouldBeTrue();

                var permissions = await provider.GetPermissionsAsync(role.Id).ConfigureAwait(false);
                permissions.Count.ShouldBe(definition.Permissions.Count);
            }
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task SeedRoles_Idempotent_DoesNotDuplicate()
    {
        await RunDataSeeders().ConfigureAwait(false);
        await RunDataSeeders().ConfigureAwait(false);

        await Run<IUserRoleDataProvider>(async provider =>
        {
            var roles = await provider.GetAllAsync().ConfigureAwait(false);
            var builtInCount = roles.Count(r => r.IsBuiltIn);
            builtInCount.ShouldBe(BuiltInRoles.All.Count);
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task SeedRoles_CreatesDefaultTeams()
    {
        await RunDataSeeders().ConfigureAwait(false);

        await Run<ITeamDataProvider, IScopedUserRoleDataProvider>(async (teamProvider, scopedProvider) =>
        {
            var teams = await teamProvider.GetAllBySpaceAsync(0).ConfigureAwait(false);

            var adminTeam = teams.FirstOrDefault(t => t.Name == "Squid Administrators");
            adminTeam.ShouldNotBeNull("Squid Administrators team should exist");

            var everyoneTeam = teams.FirstOrDefault(t => t.Name == "Everyone");
            everyoneTeam.ShouldNotBeNull("Everyone team should exist");

            // Admin team should have the System Administrator role assigned
            var adminRoles = await scopedProvider.GetByTeamIdsAsync(new List<int> { adminTeam.Id }).ConfigureAwait(false);
            adminRoles.Count.ShouldBeGreaterThanOrEqualTo(1);

            // Both built-in teams should have IsBuiltIn set
            adminTeam.IsBuiltIn.ShouldBeTrue();
            everyoneTeam.IsBuiltIn.ShouldBeTrue();
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task SeedRoles_CreatesAdminUser()
    {
        await RunDataSeeders().ConfigureAwait(false);

        await Run<IRepository>(async repository =>
        {
            var normalizedName = CurrentUsers.AdminUser.UserName.ToUpperInvariant();
            var admin = await repository.FirstOrDefaultAsync<UserAccount>(x => x.NormalizedUserName == normalizedName).ConfigureAwait(false);

            admin.ShouldNotBeNull("Admin user should exist after seeding");
            admin.UserName.ShouldBe(CurrentUsers.AdminUser.UserName);
            admin.DisplayName.ShouldBe(CurrentUsers.AdminUser.DisplayName);
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task SeedRoles_AdminInAdministratorsAndEveryoneTeams()
    {
        await RunDataSeeders().ConfigureAwait(false);

        await Run<IRepository, ITeamDataProvider>(async (repository, teamProvider) =>
        {
            var normalizedName = CurrentUsers.AdminUser.UserName.ToUpperInvariant();
            var admin = await repository.FirstOrDefaultAsync<UserAccount>(x => x.NormalizedUserName == normalizedName).ConfigureAwait(false);

            admin.ShouldNotBeNull();

            var teams = await teamProvider.GetAllBySpaceAsync(0).ConfigureAwait(false);

            var adminTeam = teams.First(t => t.Name == "Squid Administrators");
            var adminMembers = await teamProvider.GetMembersByTeamIdAsync(adminTeam.Id).ConfigureAwait(false);
            adminMembers.ShouldContain(m => m.UserId == admin.Id, "Admin should be in Squid Administrators team");

            var everyoneTeam = teams.First(t => t.Name == "Everyone");
            var everyoneMembers = await teamProvider.GetMembersByTeamIdAsync(everyoneTeam.Id).ConfigureAwait(false);
            everyoneMembers.ShouldContain(m => m.UserId == admin.Id, "Admin should be in Everyone team");
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task SeedRoles_CreatesDefaultSpaceWithOwnerTeam()
    {
        await RunDataSeeders().ConfigureAwait(false);

        await Run<IRepository, ITeamDataProvider>(async (repository, teamProvider) =>
        {
            var defaultSpace = await repository.FirstOrDefaultAsync<Space>(s => s.IsDefault).ConfigureAwait(false);

            defaultSpace.ShouldNotBeNull("Default space should exist after seeding");
            defaultSpace.Name.ShouldBe("Default");

            var teams = await teamProvider.GetAllBySpaceAsync(0).ConfigureAwait(false);
            var adminTeam = teams.First(t => t.Name == "Squid Administrators");

            defaultSpace.OwnerTeamId.ShouldBe(adminTeam.Id, "Default space OwnerTeamId should point to Administrators team");
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task SeedRoles_AdminTeamHasSpaceOwnerInDefaultSpace()
    {
        await RunDataSeeders().ConfigureAwait(false);

        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider, IRepository>(async (teamProvider, roleProvider, scopedProvider, repository) =>
        {
            var teams = await teamProvider.GetAllBySpaceAsync(0).ConfigureAwait(false);
            var adminTeam = teams.First(t => t.Name == "Squid Administrators");

            var spaceOwnerRole = await roleProvider.GetByNameAsync("Space Owner").ConfigureAwait(false);
            spaceOwnerRole.ShouldNotBeNull();

            var defaultSpace = await repository.FirstOrDefaultAsync<Space>(s => s.IsDefault).ConfigureAwait(false);
            defaultSpace.ShouldNotBeNull();

            var adminScopedRoles = await scopedProvider.GetByTeamIdsAsync(new List<int> { adminTeam.Id }).ConfigureAwait(false);
            adminScopedRoles.ShouldContain(sr => sr.UserRoleId == spaceOwnerRole.Id && sr.SpaceId == defaultSpace.Id, "Administrators should have Space Owner role scoped to Default Space");
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task SeedRoles_Idempotent_NoDuplicateSpaceOwnerAssignment()
    {
        await RunDataSeeders().ConfigureAwait(false);
        await RunDataSeeders().ConfigureAwait(false);

        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider, IRepository>(async (teamProvider, roleProvider, scopedProvider, repository) =>
        {
            var teams = await teamProvider.GetAllBySpaceAsync(0).ConfigureAwait(false);
            var adminTeam = teams.First(t => t.Name == "Squid Administrators");

            var spaceOwnerRole = await roleProvider.GetByNameAsync("Space Owner").ConfigureAwait(false);
            spaceOwnerRole.ShouldNotBeNull();

            var defaultSpace = await repository.FirstOrDefaultAsync<Space>(s => s.IsDefault).ConfigureAwait(false);
            defaultSpace.ShouldNotBeNull();

            var adminScopedRoles = await scopedProvider.GetByTeamIdsAsync(new List<int> { adminTeam.Id }).ConfigureAwait(false);
            var spaceOwnerCount = adminScopedRoles.Count(sr => sr.UserRoleId == spaceOwnerRole.Id && sr.SpaceId == defaultSpace.Id);
            spaceOwnerCount.ShouldBe(1, "Running seed twice should not create duplicate Space Owner assignments");
        }).ConfigureAwait(false);
    }

    [Theory]
    [InlineData(Squid.Message.Enums.Permission.InterruptionSubmitOverride)]
    [InlineData(Squid.Message.Enums.Permission.ProjectAccessEdit)]
    public async Task SeedRoles_ExistingSpaceOwnerRoleFromBeforeAPermission_IsReconciledToIncludeIt(Squid.Message.Enums.Permission added)
    {
        // An install upgraded from a version without the permission already has a "Space Owner"
        // row with the old permission set; startup reconciliation must grant the appended permission.
        await Run<IUserRoleDataProvider>(async provider =>
        {
            var legacy = new UserRole { Name = BuiltInRoles.SpaceOwner.Name, Description = "legacy", IsBuiltIn = true };
            await provider.AddAsync(legacy).ConfigureAwait(false);
            await provider.SetPermissionsAsync(legacy.Id, BuiltInRoles.SpaceOwner.Permissions.Where(p => p != added).Select(p => p.ToString()).ToList()).ConfigureAwait(false);
        }).ConfigureAwait(false);

        await RunDataSeeders().ConfigureAwait(false);

        await Run<IUserRoleDataProvider>(async provider =>
        {
            var spaceOwner = await provider.GetByNameAsync(BuiltInRoles.SpaceOwner.Name).ConfigureAwait(false);
            (await provider.GetPermissionsAsync(spaceOwner.Id).ConfigureAwait(false)).ShouldContain(added.ToString());

            var deployer = await provider.GetByNameAsync(BuiltInRoles.ProjectDeployer.Name).ConfigureAwait(false);
            (await provider.GetPermissionsAsync(deployer.Id).ConfigureAwait(false)).ShouldNotContain(added.ToString());
        }).ConfigureAwait(false);
    }

    [Theory]
    [InlineData("Agent Publisher")]
    [InlineData("Project Owner")]
    [InlineData("Project Publisher")]
    public async Task SeedRoles_OnAnInstallationThatPredatesABuiltInRole_AddsIt_AndLeavesCustomRolesUntouched(string added)
    {
        var addedRole = BuiltInRoles.All.Single(r => r.Name == added);
        var earlierBuiltIns = BuiltInRoles.All.Where(r => r != addedRole).ToList();
        string[] customPermissions = ["ProjectView", "DeploymentCreate"];

        await Run<IUserRoleDataProvider>(async provider =>
        {
            foreach (var definition in earlierBuiltIns) await AddRoleAsync(provider, definition.Name, true, definition.Permissions.Select(p => p.ToString()).ToList()).ConfigureAwait(false);

            await AddRoleAsync(provider, "CI deployer (custom)", false, customPermissions.ToList()).ConfigureAwait(false);
        }).ConfigureAwait(false);

        await RunDataSeeders().ConfigureAwait(false);

        await Run<IUserRoleDataProvider>(async provider =>
        {
            var role = await provider.GetByNameAsync(addedRole.Name).ConfigureAwait(false);
            role.ShouldNotBeNull("an upgraded installation must gain the new built-in role");
            role.IsBuiltIn.ShouldBeTrue();
            (await provider.GetPermissionsAsync(role.Id).ConfigureAwait(false)).OrderBy(p => p).ShouldBe(addedRole.Permissions.Select(p => p.ToString()).OrderBy(p => p));

            var custom = await provider.GetByNameAsync("CI deployer (custom)").ConfigureAwait(false);
            custom.IsBuiltIn.ShouldBeFalse();
            (await provider.GetPermissionsAsync(custom.Id).ConfigureAwait(false)).OrderBy(p => p).ShouldBe(customPermissions.OrderBy(p => p));
            (await provider.GetAllAsync().ConfigureAwait(false)).Count(r => r.IsBuiltIn).ShouldBe(BuiltInRoles.All.Count);
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task SeedRoles_ACustomRoleAlreadyNamedLikeANewBuiltIn_IsLeftUntouched()
    {
        string[] customPermissions = ["ProjectView"];

        await Run<IUserRoleDataProvider>(provider => AddRoleAsync(provider, BuiltInRoles.AgentPublisher.Name, false, customPermissions.ToList())).ConfigureAwait(false);

        await RunDataSeeders().ConfigureAwait(false);

        await Run<IUserRoleDataProvider>(async provider =>
        {
            var role = await provider.GetByNameAsync(BuiltInRoles.AgentPublisher.Name).ConfigureAwait(false);

            role.IsBuiltIn.ShouldBeFalse("the operator's own role must not be taken over by the seeder");
            (await provider.GetPermissionsAsync(role.Id).ConfigureAwait(false)).ShouldBe(customPermissions);
        }).ConfigureAwait(false);
    }

    // Code that needs the role finds it all the same, and never the operator's own of that name, whatever that one holds.
    [Theory]
    [InlineData(new[] { "Project Owner" }, "Project Owner (built-in)")]
    [InlineData(new[] { "Project Owner", "Project Owner (built-in)" }, "Project Owner (built-in, 2)")]
    [InlineData(new[] { "Project Publisher" }, "Project Publisher (built-in)")]
    [InlineData(new[] { "Project Publisher", "Project Publisher (built-in)" }, "Project Publisher (built-in, 2)")]
    public async Task SeedRoles_WhereTheNameOfARoleIsTaken_AddsItUnderAnother(string[] taken, string expected)
    {
        await Run<IUserRoleDataProvider>(async provider =>
        {
            foreach (var name in taken) await AddRoleAsync(provider, name, false, ["ProjectView", "MachineDelete"]).ConfigureAwait(false);
        }).ConfigureAwait(false);

        await RunDataSeeders().ConfigureAwait(false);
        var definition = BuiltInRoles.All.Single(r => r.Name == taken[0]);
        var first = await BuiltInAsync(definition).ConfigureAwait(false);
        await RunDataSeeders().ConfigureAwait(false);
        var second = await BuiltInAsync(definition).ConfigureAwait(false);

        (first.Name, first.IsBuiltIn).ShouldBe((expected, true));
        second.Id.ShouldBe(first.Id, "the second start finds what the first one added");
        await ShouldHaveEachBuiltInRoleOnceAsync().ConfigureAwait(false);

        await Run<IUserRoleDataProvider>(async provider =>
        {
            foreach (var name in taken)
            {
                var custom = await provider.GetByNameAsync(name).ConfigureAwait(false);

                (custom.IsBuiltIn, custom.Description).ShouldBe((false, name));
                (await provider.GetPermissionsAsync(custom.Id).ConfigureAwait(false)).ShouldBe(["ProjectView", "MachineDelete"], ignoreOrder: true);
            }
        }).ConfigureAwait(false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeedRoles_ByServersStartingAtOnce_AddsEachRoleOnce(bool isNameTaken)
    {
        if (isNameTaken) await Run<IUserRoleDataProvider>(provider => AddRoleAsync(provider, "Project Owner", false, ["ProjectView"])).ConfigureAwait(false);

        for (var start = 0; start < 3; start++) await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Run<ILifetimeScope>(scope => new BuiltInRoleSeeder().SeedAsync(scope))))).ConfigureAwait(false);

        (await BuiltInAsync(BuiltInRoles.ProjectOwner).ConfigureAwait(false)).Name.ShouldBe(isNameTaken ? "Project Owner (built-in)" : "Project Owner");
        await ShouldHaveEachBuiltInRoleOnceAsync().ConfigureAwait(false);
    }

    private async Task<UserRole> BuiltInAsync(BuiltInRoleDefinition role) => await Run<IUserRoleDataProvider, UserRole>(provider => provider.GetBuiltInAsync(role)).ConfigureAwait(false);

    private Task ShouldHaveEachBuiltInRoleOnceAsync() => Run<IUserRoleDataProvider>(async provider =>
    {
        (await provider.GetAllAsync().ConfigureAwait(false)).Count(r => r.IsBuiltIn).ShouldBe(BuiltInRoles.All.Count);

        foreach (var definition in BuiltInRoles.All)
        {
            var role = await provider.GetBuiltInAsync(definition).ConfigureAwait(false);

            (await provider.GetPermissionsAsync(role.Id).ConfigureAwait(false)).ShouldBe(definition.Permissions.Select(p => p.ToString()), ignoreOrder: true, customMessage: definition.Name);
        }
    });

    private static async Task AddRoleAsync(IUserRoleDataProvider provider, string name, bool isBuiltIn, List<string> permissions)
    {
        var role = new UserRole { Name = name, Description = name, IsBuiltIn = isBuiltIn };

        await provider.AddAsync(role).ConfigureAwait(false);
        await provider.SetPermissionsAsync(role.Id, permissions).ConfigureAwait(false);
    }

    private async Task RunDataSeeders()
    {
        await Run<ILifetimeScope>(async scope =>
        {
            var runner = new DataSeederRunner(scope);
            runner.Start();

            await Task.CompletedTask;
        }).ConfigureAwait(false);
    }
}
