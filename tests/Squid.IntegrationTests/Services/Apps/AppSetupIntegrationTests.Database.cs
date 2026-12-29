using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Enums.Apps;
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

    // The run counts what it keeps as said by a person, also in an environment where the app has no database yet.
    [Fact]
    public async Task WhatAKeyRepeats_IsNotKeptAsAPersonsDecision()
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        await FinishAsync(await RunAgainAsync(world, projectId, "1.0.1", change: c => c.Database = "postgresql"));
        await GoOnAsync();

        await StartAsync(world, await WithKeyAsync(world.Owner), c => (c.PackageId, c.ProjectId, c.Version, c.Database) = (AppPackage, projectId, "1.0.1", "postgresql"));

        (await ReadAsync(r => r.QueryNoTracking<AppSetupRun>(_ => true).OrderBy(run => run.Id).Select(run => run.Database).ToListAsync())).ShouldBe(["postgresql", null]);
    }

    // Its program is of then, its data is that of now.
    [Fact]
    public async Task GoingBackToAVersionFromBeforeTheDatabase_PublishesItsFilesAgain_WithTheDatabase()
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        await FinishAsync(await RunAgainAsync(world, projectId, "1.0.1", change: c => c.Database = "postgresql"));
        await GoOnAsync();

        var back = await RunAgainAsync(world, projectId);

        (back.Run.Status, back.Run.Version, back.Run.CopiedFrom).ShouldBe((AppSetupStatus.Waiting, "1.0.0.1", "1.0.0"), $"{back.Run.ResultCode} {back.Run.ResultDetail}");
        (await StepsReleasedAsync(projectId, "1.0.0.1")).ShouldContain(p => p.Contains(KeptFilesOfRelease.DatabaseVariable));
        (await StepsReleasedAsync(projectId, "1.0.0")).ShouldNotContain(p => p.Contains(KeptFilesOfRelease.DatabaseVariable));
    }
}
