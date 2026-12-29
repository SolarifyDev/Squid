using System.Linq;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.AppVariables;
using Squid.Core.Services.Publishing.Databases;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Message.Commands.Publishing;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>The database Squid makes for an app: who decides it, what is remembered, and what is refused rather than started without it.</summary>
public partial class PublishServiceTests
{
    private const string DatabaseInput = "Squid.Publish.Input.database";
    private const string ConnectionInput = "Squid.Publish.Input.databaseVariable";

    private readonly Mock<IAppDatabasePassword> _password = new();

    private void HasDatabases(params (int Environment, string Kind)[] stored) => _data.Setup(d => d.FindEnvironmentVariableValuesAsync(71, DatabaseInput, It.IsAny<CancellationToken>())).ReturnsAsync(stored.ToDictionary(s => s.Environment, s => s.Kind));

    private void FindsItWith(string variable) => _data.Setup(d => d.FindEnvironmentVariableValueAsync(71, ConnectionInput, 5, It.IsAny<CancellationToken>())).ReturnsAsync(variable);

    private void GivenAnAppWithDatabases(params (int Environment, string Kind)[] stored)
    {
        GivenAnAppThatKeeps();
        HasDatabases(stored);
        _volumes.Setup(v => v.FindDatabasesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
    }

    private PublishPackageCommand WithDatabase(string kind, string variable = null, string recipe = null)
    {
        var command = Keeping(null, recipe);

        if (kind != null) command.Inputs["database"] = kind;
        if (variable != null) command.Inputs["databaseVariable"] = variable;

        return command;
    }

    // given, stored for this environment (5) and for another → the value stored for this one (null: nobody said), whether there is a step for it, and whether a password is there
    [Theory]
    [InlineData(null, null, null, null, false, false)]
    [InlineData("", null, null, "", false, false)]
    [InlineData("PostgreSQL ", null, null, "postgresql", true, true)]
    [InlineData(null, "postgresql", null, "postgresql", true, true)]
    [InlineData("", "postgresql", null, "", false, false)]
    [InlineData(null, "", null, "", false, false)]
    [InlineData(null, null, "postgresql", null, true, false)]
    [InlineData("", "postgresql", "postgresql", "", true, false)]
    public async Task TheDatabase_IsRemembered_AndOnlyAnEmptyValueStopsGivingIt(string given, string here, string elsewhere, string stored, bool hasStep, bool hasPassword)
    {
        GivenAnAppWithDatabases(new (int, string)[] { (5, here), (6, elsewhere) }.Where(s => s.Item2 != null).ToArray());

        await Service().PublishAsync(WithDatabase(given), CancellationToken.None);

        var application = _applications.Single();
        application.InputValues.GetValueOrDefault("database").ShouldBe(stored);
        application.Plan.Steps.Any(s => s.Name == AppDatabase.StepName).ShouldBe(hasStep);
        _password.Verify(p => p.EnsureAsync(It.IsAny<int>(), 5, It.IsAny<CancellationToken>()), hasPassword ? Times.Once() : Times.Never());
    }

    // An app nobody made a database for is published exactly as before.
    [Fact]
    public async Task WithoutADatabase_NothingOfItIsAsked()
    {
        GivenAnAppWithDatabases();

        await Service().PublishAsync(WithDatabase(null), CancellationToken.None);

        _applications.Single().InputValues.Keys.ShouldNotContain(k => k.StartsWith("database", StringComparison.Ordinal));
        _variableTarget.Database.ShouldBe(new DatabaseConnectionChange(null, null));
    }

    // before, asked, whether a person is there → refused
    [Theory]
    [InlineData(null, "postgresql", false, true)]
    [InlineData("", "postgresql", false, true)]
    [InlineData("postgresql", "", false, true)]
    [InlineData("postgresql", " ", false, true)]
    [InlineData(null, "postgresql", true, false)]
    [InlineData("postgresql", "", true, false)]
    [InlineData("postgresql", "PostgreSQL", false, false)]
    [InlineData("postgresql", null, false, false)]
    [InlineData(null, "", false, false)]
    public async Task MakingADatabase_OrGivingItUp_IsAPersonsDecision(string before, string asked, bool isPerson, bool refused)
    {
        GivenAnAppWithDatabases(before == null ? [] : [(5, before)]);
        _person.Setup(p => p.IsThere).Returns(isPerson);

        var thrown = await Record.ExceptionAsync(() => Service().PublishAsync(WithDatabase(asked), CancellationToken.None));

        if (refused) thrown.ShouldBeOfType<RecipeInputInvalidException>().ShouldSatisfyAllConditions(r => r.Input.ShouldBe("database"), r => r.Reason.ShouldContain("only a person"), _ => _applications.ShouldBeEmpty());
        else thrown.ShouldBeNull();

        PreviewsAsANewProject();
        await Should.NotThrowAsync(() => Service().PreviewAsync(WithDatabase(asked), CancellationToken.None));
    }

    // Nobody can have asked for a database of an app that is not there yet, so an agent's first publish is refused too.
    [Fact]
    public async Task ADatabaseForANewApp_IsAPersonsDecisionToo()
    {
        StoredPackage(DockerfileOnly());

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(WithDatabase("postgresql"), CancellationToken.None))).Input.ShouldBe("database");
    }

    // asked, stored, what the project names → the variable
    [Theory]
    [InlineData(null, null, null, "DATABASE_URL")]
    [InlineData(null, null, "POSTGRES_URL", "POSTGRES_URL")]
    [InlineData(null, "MY_DB", "POSTGRES_URL", "MY_DB")]
    [InlineData("OTHER", "MY_DB", "POSTGRES_URL", "OTHER")]
    [InlineData(" ", "MY_DB", null, "MY_DB")]
    public async Task TheVariable_IsTheOneAskedFor_ElseTheOneItHas_ElseTheOneTheProjectNames(string asked, string stored, string named, string expected)
    {
        GivenAnAppWithDatabases((5, "postgresql"));
        FindsItWith(stored);
        var facts = DockerfileOnly();
        if (named != null) facts.Variables = [new PackageVariable { Name = named }];
        StoredPackage(facts);

        await Service().PublishAsync(WithDatabase(null, asked), CancellationToken.None);

        _applications.Single().InputValues["databaseVariable"].ShouldBe(expected);
        _variableTarget.Database.ShouldBe(new DatabaseConnectionChange(stored, expected));
    }

    [Fact]
    public async Task OnceItGetsNone_TheVariableIsTakenAwayAndForgotten()
    {
        GivenAnAppWithDatabases((5, "postgresql"));
        FindsItWith("DATABASE_URL");

        await Service().PublishAsync(WithDatabase("", "OTHER"), CancellationToken.None);

        _applications.Single().InputValues["databaseVariable"].ShouldBeEmpty();
        _variableTarget.Database.ShouldBe(new DatabaseConnectionChange("DATABASE_URL", null));
    }

    [Theory]
    [InlineData("mysql", null, "database")]
    [InlineData("postgresql", "NOT A NAME", "databaseVariable")]
    public async Task AnythingSquidCannotMake_IsRefused(string kind, string variable, string input)
    {
        GivenAnAppWithDatabases();

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(WithDatabase(kind, variable), CancellationToken.None))).Input.ShouldBe(input);
        _applications.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("static-site")]
    [InlineData("kubernetes-containers")]
    public async Task ARecipeThatCannotMakeOne_IsRefused_AndNeverLeavesItOutSilently(string recipe)
    {
        StoredPackage(StaticAndDockerfile());
        GivenTheApp();
        HasDatabases((5, "postgresql"));

        var refused = await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(WithDatabase(null, recipe: recipe), CancellationToken.None));

        (refused.Input, refused.Reason.Contains(recipe, StringComparison.Ordinal)).ShouldBe(("database", true));
        _applications.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", false)]
    public async Task OnSeveralServers_ThereIsNoDatabase(string given, bool refused)
    {
        GivenAnAppWithDatabases((5, "postgresql"));
        PreviewsAsANewProject();
        var command = WithDatabase(given);
        _targets = [Server(2), Server(1)];

        foreach (var act in new Func<Task>[] { () => Service().PublishAsync(command, CancellationToken.None), () => Service().PreviewAsync(command, CancellationToken.None) })
        {
            var thrown = await Record.ExceptionAsync(act);

            if (!refused) thrown.ShouldBeNull();
            else thrown.ShouldBeOfType<RecipeInputInvalidException>().ShouldSatisfyAllConditions(r => r.Input.ShouldBe("database"), r => r.Reason.ShouldContain("2 servers (web-01, web-02)"));
        }
    }

    // what is asked for, what is stored, whether the release's steps know of it → refused
    [Theory]
    [InlineData(null, "postgresql", false, true)]
    [InlineData("postgresql", null, false, true)]
    [InlineData(null, "postgresql", true, false)]
    [InlineData("", "postgresql", false, false)]
    [InlineData(null, null, false, false)]
    public async Task AVersionFromBeforeTheDatabase_IsRefused(string given, string stored, bool released, bool refused)
    {
        GivenARelease(passesVariables: false);
        StoredPackage(DockerfileOnly());
        _person.Setup(p => p.IsThere).Returns(true);
        if (stored != null) HasDatabases((5, stored));
        if (released) GivenTheReleaseRuns($"read #{{{DatabaseInput}}}");

        var thrown = await Record.ExceptionAsync(() => Service().PublishAsync(WithDatabase(given), CancellationToken.None));

        if (!refused) thrown.ShouldBeNull();
        else thrown.ShouldBeOfType<ReleaseWithoutSettingsException>().ShouldSatisfyAllConditions(r => r.Missing.ShouldBe("database"), r => r.Input.ShouldBe("database"), r => r.Reason.ShouldContain("as a new version"));
    }

    // Its snapshot can still say that there is none, or have no password.
    [Theory]
    [InlineData("postgresql", true)]
    [InlineData("", true)]
    [InlineData(null, false)]
    public async Task ARelease_GetsTheDatabaseOfToday(string stored, bool refreshed)
    {
        GivenARelease(passesVariables: false);
        StoredPackage(DockerfileOnly());
        GivenTheReleaseRuns($"read #{{{DatabaseInput}}}");
        if (stored != null) HasDatabases((5, stored));

        await Service().PublishAsync(WithDatabase(null), CancellationToken.None);

        SnapshotRefreshed(refreshed ? Times.Once() : Times.Never());
    }

    // Another variable for the address is no matter of the steps.
    [Theory]
    [InlineData("postgresql", null, null, false, true)]
    [InlineData(null, "postgresql", null, false, true)]
    [InlineData(null, "postgresql", null, true, false)]
    [InlineData(null, "postgresql", "OTHER", true, false)]
    [InlineData("", "postgresql", null, false, false)]
    public async Task StepsChangedByHand_ThatDoNotStartIt_AreRefusedBeforeAnythingIsStored(string asked, string has, string variable, bool knows, bool refused)
    {
        GivenAnAppOf1917(p => p.StepSnapshots[1].ActionSnapshots[0].Properties[BuildScript] += knows ? $"\nread #{{{DatabaseInput}}}" : "\necho mine");
        _person.Setup(p => p.IsThere).Returns(true);
        if (has != null) HasDatabases((5, has));
        _data.Setup(d => d.FindEnvironmentVariableValueAsync(71, DatabaseInput, 5, It.IsAny<CancellationToken>())).ReturnsAsync(has);
        _targets = [Server(1)];
        var command = Answer("keep");
        if (asked != null) command.Inputs["database"] = asked;
        if (variable != null) command.Inputs["databaseVariable"] = variable;

        var thrown = await Record.ExceptionAsync(() => Service().PublishAsync(command, CancellationToken.None));

        if (!refused) { thrown.ShouldBeNull(); return; }

        thrown.ShouldBeOfType<RecipeInputInvalidException>().ShouldSatisfyAllConditions(r => r.Input.ShouldBe("database"), r => r.Reason.ShouldContain("do not start its database"));
        _applications.ShouldBeEmpty();
    }

    // ── The preview ─────────────────────────────────────────────────────────

    private void NeedsPostgres(params PackageFinding[] more)
    {
        var facts = DockerfileOnly();
        facts.Findings = [new PackageFinding { Key = PackageFindingKeys.Service, Value = "postgresql", Source = new PackageFindingSource { File = "package.json", Line = 3 } }, .. more];

        StoredPackage(facts);
    }

    [Theory]
    [InlineData(null, null, null, null, false)]
    [InlineData("postgresql", null, "postgresql", null, false)]
    [InlineData(null, "postgresql", "postgresql", "postgresql", true)]
    [InlineData("", "postgresql", null, "postgresql", false)]
    [InlineData(null, "", null, null, false)]
    public async Task ThePreview_SaysWhichDatabaseItGets_AndThatChangedTablesStay(string given, string stored, string kind, string before, bool saysMigrations)
    {
        GivenAnAppWithDatabases(stored == null ? [] : [(5, stored)]);
        PreviewsAsTheApp();
        var facts = DockerfileOnly();
        facts.Findings = [new PackageFinding { Key = PackageFindingKeys.Migrations, Value = "prisma" }];
        StoredPackage(facts);

        var database = (await Service().PreviewAsync(WithDatabase(given), CancellationToken.None)).Database;

        (database?.Kind, database?.KindBefore, database?.Migrations).ShouldBe((kind, before, saysMigrations ? "prisma" : null));
        database?.Variables.ShouldBe(kind == null ? null : ["DATABASE_URL"]);
    }

    [Theory]
    [InlineData(null, null, false, true)]
    [InlineData(null, null, true, false)]      // it has an address already
    [InlineData(null, "", false, false)]       // a person said no before
    [InlineData("", null, false, false)]
    [InlineData("postgresql", null, false, false)]
    public async Task ThePreview_AsksWhereTheAppGetsItsDatabase_UntilSomebodyAnswered(string given, string stored, bool hasAddress, bool isAsked)
    {
        GivenAnAppWithDatabases(stored == null ? [] : [(5, stored)]);
        PreviewsAsTheApp();
        NeedsPostgres();
        _variables = new AppVariablePlan { NamesInEnvironment = hasAddress ? ["DATABASE_URL"] : [] };

        var needed = (await Service().PreviewAsync(WithDatabase(given), CancellationToken.None)).Database?.Needed;

        (needed?.Kind, needed?.File, needed?.Variable).ShouldBe(isAsked ? ("postgresql", "package.json", "DATABASE_URL") : (null, null, null));
    }

    // machine, environment, whether it was ever made → said
    [Theory]
    [InlineData(9, 5, true, true)]
    [InlineData(1, 5, true, false)]
    [InlineData(9, 6, true, false)]
    [InlineData(9, 5, false, false)]
    public async Task ThePreview_NamesTheServerThatHasTheData_WhenTheTargetHasNot(int machine, int environment, bool isMade, bool isSaid)
    {
        GivenAnAppWithDatabases((5, "postgresql"));
        PreviewsAsTheApp();
        _volumes.Setup(v => v.FindDatabasesAsync(70, It.IsAny<CancellationToken>())).ReturnsAsync([new ServerVolume { MachineId = machine, MachineName = "office", EnvironmentId = environment, IsMade = isMade }]);

        (await Service().PreviewAsync(WithDatabase(null), CancellationToken.None)).Database.OnlyOnServer.ShouldBe(isSaid ? "office" : null);
    }
}
