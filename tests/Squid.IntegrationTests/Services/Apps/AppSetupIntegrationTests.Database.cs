using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Models.Publishing;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>The database of an app, given with a run: the person is gone when it publishes, so whether they may decide it is asked when it starts.</summary>
public partial class AppSetupIntegrationTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("postgresql", "DB_URL")]
    [InlineData("", null)]
    public async Task TheDatabase_IsKnownToTheRun_AndPublishedWithIt(string kind, string variable)
    {
        var (world, state) = await PublishedAppRunAsync(c => (c.Database, c.DatabaseVariable) = (kind, variable));

        (state.Run.Database, state.Run.DatabaseVariable).ShouldBe((kind, variable));
        (await InputAsync(state, PlanInputNames.Database)).ShouldBe(kind);
        (await AppOfAsync(world, state.Run.ProjectId.ShouldNotBeNull())).DatabaseVariable.ShouldBe(variable);
    }

    [Fact]
    public async Task AKey_NeverHasADatabaseMade()
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        var key = await WithKeyAsync(world.Owner);
        var runs = await CountAsync<AppSetupRun>();

        var refused = await Should.ThrowAsync<RecipeInputInvalidException>(() => StartAsync(world, key, c => (c.PackageId, c.ProjectId, c.Version, c.Database) = (AppPackage, projectId, "1.0.1", "postgresql")));

        refused.Input.ShouldBe(PlanInputNames.Database);
        (await CountAsync<AppSetupRun>()).ShouldBe(runs);
    }
}
