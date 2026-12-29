using System.Linq;
using Squid.Core.Services.Publishing.AppVariables;
using Squid.Core.Services.Publishing.Databases;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>The variables an app finds its database with: Squid writes and removes its own, and never one a person gave.</summary>
public partial class AppVariableServiceTests
{
    private const string Address = "postgresql://app:#{Squid.Publish.Database.Password}@squid-database:5432/app";

    private Task<AppVariablePlan> PlanDatabaseAsync(string before, string now, params AppVariableModel[] given) => new AppVariableService(_data.Object, _scope.Object, _authorization.Object, _user.Object).PlanAsync(App, SpaceId, new PublishTarget(EnvironmentId, 9) { Database = new DatabaseConnectionChange(before, now) }, given, CancellationToken.None);

    private static string Changes(AppVariablePlan plan) => string.Join(' ', plan.Variables.Select(v => $"{v.Change}:{v.Name}"));

    [Fact]
    public async Task TheAddress_NamesThePassword_AndAsksForNoPermission()
    {
        _mayEdit = _maySee = false;

        var plan = await PlanDatabaseAsync(null, "DATABASE_URL");

        plan.Variables.Single().ShouldBe(new PlannedAppVariable("DATABASE_URL", AppVariableChange.Set, false, Address));
        (plan.HasAny, plan.HasAnyInEnvironment, plan.ChangesAnything).ShouldBe((true, true, true));
        plan.NamesInEnvironment.ShouldBe(["DATABASE_URL"]);
        _asked.ShouldBeEmpty();
    }

    // It must not open a way to change others without that permission.
    [Fact]
    public async Task OtherVariablesGivenWithIt_AreAskedForAsEver()
    {
        _mayEdit = false;

        await Should.ThrowAsync<Squid.Core.Services.Authorization.Exceptions.PermissionDeniedException>(() => PlanDatabaseAsync(null, "DATABASE_URL", new AppVariableModel { Name = "A", Value = "1" }));
    }

    // what it had, what it gets, what is stored → what happens
    [Theory]
    [InlineData("DATABASE_URL", "DATABASE_URL", Address, "")]
    [InlineData("DATABASE_URL", "DATABASE_URL", null, "Set:DATABASE_URL")]
    [InlineData("DATABASE_URL", "DATABASE_URL", Address + "?sslmode=disable", "")]        // a person's own setting stays
    [InlineData("DATABASE_URL", null, Address, "Remove:DATABASE_URL")]
    [InlineData("DATABASE_URL", null, "postgresql://mine", "")]                           // theirs by now
    [InlineData("DATABASE_URL", "OTHER", Address, "Set:OTHER Remove:DATABASE_URL")]
    [InlineData(null, "DATABASE_URL", Address, "")]                                       // left from before
    [InlineData(null, null, "postgresql://mine", "")]
    public async Task OnlyWhatSquidWrote_IsChangedOrRemoved(string before, string now, string stored, string expected)
    {
        if (stored != null) Stored("DATABASE_URL", stored, false, EnvironmentId);

        Changes(await PlanDatabaseAsync(before, now)).ShouldBe(expected);
    }

    [Theory]
    [InlineData("postgresql://mine", false, true)]
    [InlineData(Address, true, true)]       // a secret is never compared
    [InlineData("postgresql://mine", false, false)]
    public async Task AnAddressOfTheAppsOwn_IsNeverWrittenOver(string value, bool secret, bool isForThisEnvironmentOnly)
    {
        Stored("database_url", value, secret, isForThisEnvironmentOnly ? [EnvironmentId] : []);

        var refused = await Should.ThrowAsync<RecipeInputInvalidException>(() => PlanDatabaseAsync(null, "DATABASE_URL"));

        (refused.Input, refused.Reason.Contains("does not write over it")).ShouldBe(("database", true));
        refused.Message.ShouldNotContain("mine");
    }

    [Fact]
    public async Task OneGivenInTheSamePublish_IsNotWrittenOverEither()
    {
        await Should.ThrowAsync<RecipeInputInvalidException>(() => PlanDatabaseAsync(null, "DATABASE_URL", new AppVariableModel { Name = "DATABASE_URL", Value = "postgresql://mine" }));
    }

    [Fact]
    public async Task TakenAwayInTheSamePublish_ItMakesRoom()
    {
        Stored("DATABASE_URL", "postgresql://mine", true, EnvironmentId);

        Changes(await PlanDatabaseAsync(null, "DATABASE_URL", new AppVariableModel { Name = "DATABASE_URL", Remove = true })).ShouldBe("Set:DATABASE_URL");
    }

    [Fact]
    public async Task SeveralVariables_ComeAndGoTogether()
    {
        Stored("OTHER", "x", false, 6);

        Changes(await PlanDatabaseAsync(null, "PGHOST")).ShouldBe("Set:PGHOST Set:PGPORT Set:PGUSER Set:PGDATABASE Set:PGPASSWORD");
    }

    // With nothing left the app has the script it had before.
    [Fact]
    public async Task OnceTheAddressIsGone_TheAppHasNoVariables()
    {
        Stored("DATABASE_URL", Address, false, EnvironmentId);

        var plan = await PlanDatabaseAsync("DATABASE_URL", null);

        (plan.HasAny, plan.HasAnyInEnvironment, plan.NamesInEnvironment.Count).ShouldBe((false, false, 0));
    }
}
