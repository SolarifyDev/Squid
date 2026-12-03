using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Machines;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Machines;

/// <summary>
/// Machine policies belong to a space, against real Postgres with the real DbUp schema: every space gets exactly one default policy (the
/// seeder path, the space-creation path, two callers racing, and the unique index that arbitrates), a policy stored without a space is
/// placed in the default space, the data provider's space queries, and the by-id read background jobs (health sweep, cleanup) use for
/// machines of every space.
/// </summary>
public class MachinePolicySpaceIntegrationTests : IntegrationTestBase<MachinePolicySpaceIntegrationTests>
{
    public MachinePolicySpaceIntegrationTests() : base("MachinePolicySpace", "squid_it_machine_policy_space")
    {
    }

    [Fact]
    public async Task EnsureForAllSpaces_GivesEverySpaceExactlyOneDefault_KeepsAnExistingOne_AndIsIdempotent()
    {
        await SeedSpacesAsync(1, 2, 3);
        var existing = await AddPolicyAsync(1, "Default Machine Policy", isDefault: true);

        var created = await Run<IDefaultMachinePolicyProvisioner, int>(p => p.EnsureForAllSpacesAsync(CancellationToken.None));
        var again = await Run<IDefaultMachinePolicyProvisioner, int>(p => p.EnsureForAllSpacesAsync(CancellationToken.None));

        created.ShouldBe(2);
        again.ShouldBe(0);
        (await DefaultsBySpaceAsync()).ShouldBe(new Dictionary<int, int> { [1] = 1, [2] = 1, [3] = 1 });
        (await Run<IMachinePolicyDataProvider, MachinePolicy>(p => p.GetDefaultAsync(1))).Id.ShouldBe(existing);
    }

    [Fact]
    public async Task EnsureForAllSpaces_StoresTheDefaultPolicyContent_ForEachSpace()
    {
        await SeedSpacesAsync(1, 2);

        await Run<IDefaultMachinePolicyProvisioner>(p => p.EnsureForAllSpacesAsync(CancellationToken.None));

        var stored = await Run<IMachinePolicyDataProvider, MachinePolicy>(p => p.GetDefaultAsync(2));
        var expected = DefaultMachinePolicyProvisioner.BuildDefaultPolicy(2);

        expected.Id = stored.Id;

        MachinePolicyService.ToDto(stored).ShouldBeEquivalentTo(MachinePolicyService.ToDto(expected));
    }

    /// <summary>
    /// Policies stored without a space are placed in the default space (space 1 here, whatever its id). A spaceless default stays the default
    /// only when it is the first one and the default space has none, so the space never ends up with two.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnsureForAllSpaces_PlacesSpacelessPoliciesInTheDefaultSpace(bool defaultSpaceHasADefault)
    {
        await SeedSpacesAsync(1, 2);
        var ownDefault = defaultSpaceHasADefault ? await AddPolicyAsync(1, "own default", isDefault: true) : 0;
        var spacelessDefault = await AddRawPolicyAsync(0, "spaceless default", isDefault: true);
        var secondSpacelessDefault = await AddRawPolicyAsync(-1, "second spaceless default", isDefault: true);
        var spaceless = await AddRawPolicyAsync(0, "spaceless", isDefault: false);

        await Run<IDefaultMachinePolicyProvisioner>(p => p.EnsureForAllSpacesAsync(CancellationToken.None));

        var rows = await Run<SquidDbContext, List<MachinePolicy>>(db => db.Set<MachinePolicy>().AsNoTracking().ToListAsync());

        rows.Where(r => new[] { spacelessDefault, secondSpacelessDefault, spaceless }.Contains(r.Id)).ShouldAllBe(r => r.SpaceId == 1);
        rows.Where(r => r.SpaceId == 1 && r.IsDefault).Select(r => r.Id).ShouldBe([defaultSpaceHasADefault ? ownDefault : spacelessDefault]);
        rows.ShouldNotContain(r => r.SpaceId <= 0);
    }

    [Fact]
    public async Task EnsureAsync_TwoCallersRacing_CreateOneDefault()
    {
        await SeedSpacesAsync(1, 2);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Run<IDefaultMachinePolicyProvisioner>(p => p.EnsureAsync(2, CancellationToken.None))));

        (await DefaultsBySpaceAsync()).ShouldBe(new Dictionary<int, int> { [2] = 1 });
    }

    [Fact]
    public async Task UniqueIndex_RefusesASecondDefaultInOneSpace_ButNotInAnother()
    {
        await SeedSpacesAsync(1, 2);
        await AddPolicyAsync(1, "first", isDefault: true);
        await AddPolicyAsync(2, "other space", isDefault: true);
        await AddPolicyAsync(1, "not default", isDefault: false);

        var refused = await Should.ThrowAsync<DbUpdateException>(() => AddPolicyAsync(1, "second", isDefault: true));

        refused.InnerException.ShouldBeOfType<PostgresException>().SqlState.ShouldBe("23505");
    }

    [Fact]
    public async Task DataProvider_SpaceQueries_ReturnOnlyThatSpacesPolicies()
    {
        await SeedSpacesAsync(1, 2);
        var a = await AddPolicyAsync(1, "a", isDefault: true);
        var b = await AddPolicyAsync(1, "b", isDefault: false);
        var c = await AddPolicyAsync(2, "c", isDefault: true);

        var bySpace = await Run<IMachinePolicyDataProvider, List<MachinePolicy>>(p => p.GetBySpaceAsync(1));
        var page = await Run<IMachinePolicyDataProvider, PagedResult<MachinePolicy>>(p => p.GetPageAsync(2, 0, 50));
        var all = await Run<IMachinePolicyDataProvider, PagedResult<MachinePolicy>>(p => p.GetPageAsync(null, 0, 50));

        bySpace.Select(p => p.Id).ShouldBe([a, b], ignoreOrder: true);
        page.Items.Select(p => p.Id).ShouldBe([c]);
        page.TotalCount.ShouldBe(1);
        all.Items.Select(p => p.Id).ShouldBe([a, b, c], ignoreOrder: true);
        (await Run<IMachinePolicyDataProvider, MachinePolicy>(p => p.GetDefaultAsync(2))).Id.ShouldBe(c);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task DataProvider_NamingNoSpace_MeansTheDefaultSpace(int spaceId)
    {
        await SeedSpacesAsync(1, 2);
        var defaultOfSpaceOne = await AddPolicyAsync(1, "default", isDefault: true);

        var added = new MachinePolicy { Name = "spaceless", SpaceId = spaceId };
        await Run<IMachinePolicyDataProvider>(p => p.AddAsync(added));

        added.SpaceId.ShouldBe(1);
        (await Run<IMachinePolicyDataProvider, MachinePolicy>(p => p.GetDefaultAsync(spaceId))).Id.ShouldBe(defaultOfSpaceOne);
    }

    /// <summary>Background jobs (health sweep, cleanup) read a machine's policy by id, whatever space the machine and the policy are in.</summary>
    [Fact]
    public async Task ReadById_ReachesAPolicyOfEverySpace()
    {
        await SeedSpacesAsync(1, 2);
        var ofSpaceTwo = await AddPolicyAsync(2, "space two", isDefault: false);

        (await Run<IMachinePolicyDataProvider, MachinePolicy>(p => p.GetByIdAsync(ofSpaceTwo))).SpaceId.ShouldBe(2);
    }

    // Starts from no spaces and no policies: the data seeders run when the container starts, so the first test of the class finds the default space and its policy.
    private async Task SeedSpacesAsync(params int[] ids)
    {
        await Run<SquidDbContext>(async db =>
        {
            await db.Set<MachinePolicy>().ExecuteDeleteAsync();
            await db.Set<Space>().ExecuteDeleteAsync();

            foreach (var id in ids) db.Set<Space>().Add(new Space { Id = id, Name = $"Space {id}", Slug = $"space-{id}", IsDefault = id == ids[0] });

            await db.SaveChangesAsync();
        });
    }

    private async Task<int> AddPolicyAsync(int spaceId, string name, bool isDefault)
    {
        var policy = new MachinePolicy { Name = name, SpaceId = spaceId, IsDefault = isDefault };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(policy);
            await unitOfWork.SaveChangesAsync();
        });

        return policy.Id;
    }

    // A row exactly as an older release could have stored it, bypassing the data provider that now places a spaceless policy.
    private async Task<int> AddRawPolicyAsync(int spaceId, string name, bool isDefault)
    {
        var ids = await Run<SquidDbContext, List<int>>(db => db.Database.SqlQuery<int>($"INSERT INTO machine_policy (space_id, name, is_default) VALUES ({spaceId}, {name}, {isDefault}) RETURNING id AS \"Value\"").ToListAsync());

        return ids.Single();
    }

    private async Task<Dictionary<int, int>> DefaultsBySpaceAsync() => await Run<SquidDbContext, Dictionary<int, int>>(db => db.Set<MachinePolicy>().AsNoTracking().Where(p => p.IsDefault).GroupBy(p => p.SpaceId).ToDictionaryAsync(g => g.Key, g => g.Count()));
}
