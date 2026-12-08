using Squid.Core.Services.Machines;

namespace Squid.Core.Services.DataSeeding;

/// <summary>Gives every space that has none its default machine policy: the spaces that existed before policies belonged to a space, and the default space created just before this runs. A space created later gets its default from <c>SpaceService</c>.</summary>
public class DefaultMachinePolicySeeder : IDataSeeder
{
    public int Order => 500;

    public async Task SeedAsync(ILifetimeScope scope)
    {
        var created = await scope.Resolve<IDefaultMachinePolicyProvisioner>().EnsureForAllSpacesAsync(CancellationToken.None).ConfigureAwait(false);

        Log.Information("Default machine policy seeding complete: {Created} policy(ies) created", created);
    }
}
