using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.Message.Constants;

namespace Squid.IntegrationTests.Services.Authorization;

public class BuiltInRoleSeederIntegrationTests : TestBase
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
            var teams = await teamProvider.GetAllSystemTeamsAsync().ConfigureAwait(false);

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

            var teams = await teamProvider.GetAllSystemTeamsAsync().ConfigureAwait(false);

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

            var teams = await teamProvider.GetAllSystemTeamsAsync().ConfigureAwait(false);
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
            var teams = await teamProvider.GetAllSystemTeamsAsync().ConfigureAwait(false);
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
            var teams = await teamProvider.GetAllSystemTeamsAsync().ConfigureAwait(false);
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

    [Fact]
    public async Task SeedRoles_TwoCompleteRuns_KeepSingleAdministratorsTeamStableOwnershipAndOneDefaultSpaceOwnerRole()
    {
        await RunDataSeeders().ConfigureAwait(false);

        var ownerTeamIdBeforeSeeding = await Run<IRepository, int?>(async repository =>
            (await repository.FirstOrDefaultAsync<Space>(s => s.IsDefault).ConfigureAwait(false)).OwnerTeamId).ConfigureAwait(false);

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var defaultSpace = await repository.FirstOrDefaultAsync<Space>(s => s.IsDefault).ConfigureAwait(false);
            var administrators = await repository.FirstOrDefaultAsync<Team>(t => t.Name == BuiltInTeamNames.Administrators).ConfigureAwait(false);
            defaultSpace.ShouldNotBeNull();
            administrators.ShouldNotBeNull();
            defaultSpace.OwnerTeamId = administrators.Id;
            await repository.UpdateAsync(defaultSpace).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);

        var ownerTeamIdAfterFirstRun = await Run<IRepository, int?>(async repository =>
            (await repository.FirstOrDefaultAsync<Space>(s => s.IsDefault).ConfigureAwait(false)).OwnerTeamId).ConfigureAwait(false);

        await RunDataSeeders().ConfigureAwait(false);

        var ownerTeamIdAfterSecondRun = await Run<IRepository, int?>(async repository =>
        {
            var administrators = await repository.ToListAsync<Team>(t => t.Name == BuiltInTeamNames.Administrators).ConfigureAwait(false);
            administrators.Count.ShouldBe(1, "a second seeder run must not create another Squid Administrators team");

            var defaultSpace = await repository.FirstOrDefaultAsync<Space>(s => s.IsDefault).ConfigureAwait(false);
            defaultSpace.ShouldNotBeNull();

            var spaceOwnerRole = await repository.FirstOrDefaultAsync<UserRole>(r => r.Name == BuiltInRoles.SpaceOwner.Name).ConfigureAwait(false);
            spaceOwnerRole.ShouldNotBeNull();

            var scopedRoles = await repository.ToListAsync<ScopedUserRole>(sr =>
                sr.TeamId == administrators[0].Id
                && sr.UserRoleId == spaceOwnerRole.Id
                && sr.SpaceId == defaultSpace.Id).ConfigureAwait(false);
            scopedRoles.Count.ShouldBe(1, "a second seeder run must not create another Default Space Owner assignment");

            return defaultSpace.OwnerTeamId;
        }).ConfigureAwait(false);

        ownerTeamIdAfterSecondRun.ShouldBe(ownerTeamIdAfterFirstRun, "a second seeder run must not move Default Space ownership to a duplicate team");
    }

    [Fact]
    public async Task SeedRoles_ExistingSpaceOwnerRoleFromBeforeTheOverridePermission_IsReconciledToIncludeIt()
    {
        // An install upgraded from a version without InterruptionSubmitOverride already has a "Space Owner"
        // row with the old permission set; startup reconciliation must grant the appended permission.
        await Run<IUserRoleDataProvider>(async provider =>
        {
            var legacy = new UserRole { Name = BuiltInRoles.SpaceOwner.Name, Description = "legacy", IsBuiltIn = true };
            await provider.AddAsync(legacy).ConfigureAwait(false);
            await provider.SetPermissionsAsync(legacy.Id, BuiltInRoles.SpaceOwner.Permissions.Where(p => p != Squid.Message.Enums.Permission.InterruptionSubmitOverride).Select(p => p.ToString()).ToList()).ConfigureAwait(false);
        }).ConfigureAwait(false);

        await RunDataSeeders().ConfigureAwait(false);

        await Run<IUserRoleDataProvider>(async provider =>
        {
            var spaceOwner = await provider.GetByNameAsync(BuiltInRoles.SpaceOwner.Name).ConfigureAwait(false);
            (await provider.GetPermissionsAsync(spaceOwner.Id).ConfigureAwait(false)).ShouldContain(nameof(Squid.Message.Enums.Permission.InterruptionSubmitOverride));

            var deployer = await provider.GetByNameAsync(BuiltInRoles.ProjectDeployer.Name).ConfigureAwait(false);
            (await provider.GetPermissionsAsync(deployer.Id).ConfigureAwait(false)).ShouldNotContain(nameof(Squid.Message.Enums.Permission.InterruptionSubmitOverride));
        }).ConfigureAwait(false);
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
