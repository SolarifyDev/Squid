using System.Linq;
using Shouldly;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Models.Publishing;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>
/// The database Squid makes for an app, whatever happens in between. Fidelity tier: HIGH, see <see cref="PublishRecipeDockerTest"/>. On GitHub with the PostgreSQL a new database really gets; a developer's
/// machine that has only an older one uses that.
/// </summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public class PublishDatabaseDockerE2ETests : PublishRecipeDockerTest
{
    private static readonly int Version = OnThisMachine();

    // Counts its starts in the database, and shows the number and what it was given.
    private const string CountsInTheDatabase = "psql -q \"$DATABASE_URL\" -c 'create table if not exists starts (at timestamptz default now())' -c 'insert into starts default values' && psql -tA \"$DATABASE_URL\" -c 'select count(*) from starts' > /shown; exec nc -lk -p 8080 -e /answer";

    private static readonly string Client = $"postgres:{Version}-alpine";

    private static int OnThisMachine()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" || HasImage(AppDatabase.Version) || !HasImage(16)) return AppDatabase.Version;

        return 16;
    }

    private static bool HasImage(int version) => DockerHost.IsUsable() && Docker("image", "inspect", $"postgres:{version}-alpine").ExitCode == 0;

    private static ScriptRun Docker(params string[] arguments) => Run("docker", arguments, null, TimeSpan.FromSeconds(90));

    private static PublishedApp NewApp() => WithConnection(new PublishedApp { Database = AppDatabaseKinds.PostgreSql });

    // As the deployment does: the variable names the password's variable, which is filled in when the script is given its file.
    private static PublishedApp WithConnection(PublishedApp app)
    {
        app.Variables = DatabaseConnection.For(DatabaseConnection.UsualVariable).ToDictionary(v => v.Name, v => v.Value.Replace("#{" + AppDatabase.PasswordVariable + "}", app.DatabasePassword));

        return app;
    }

    private const string Answer = "#!/bin/sh\nwhile IFS= read -r line && [ \"${line%?}\" ]; do :; done\nprintf 'HTTP/1.1 200 OK\\r\\nContent-Length: %s\\r\\nConnection: close\\r\\n\\r\\n' \"$(wc -c < /shown)\"\ncat /shown\n";

    private static (string Path, string Content)[] App() => [("app/Dockerfile", $"FROM {Client}\nCOPY --chmod=755 answer /answer\nEXPOSE 8080\nENTRYPOINT []\nCMD {Shell(CountsInTheDatabase)}\n"), ("app/answer", Answer)];

    private static async Task<ScriptRun> MadeAsync(PublishedApp app)
    {
        var run = await app.RunDatabaseStepAsync(Version);

        run.ExitCode.ShouldBe(0, run.Describe("the database must be there"));

        return run;
    }

    private static async Task<ScriptRun> RefusedAsync(PublishedApp app, string code)
    {
        var run = await app.RunDatabaseStepAsync(Version);

        run.ExitCode.ShouldNotBe(0, run.Describe("it must be refused"));
        Outcome(run).FailureCode.ShouldBe(code, run.Describe("the reason"));

        return run;
    }

    private static string Sql(PublishedApp app, string statement, string database = "app", string user = "app")
    {
        var run = Docker("exec", app.DatabaseContainer, "psql", "-h", "127.0.0.1", "-U", user, "-d", database, "-tA", "-c", statement);

        run.ExitCode.ShouldBe(0, run.Describe(statement));

        return run.Output.Trim();
    }

    private static string[] VolumesOf(PublishedApp app) => Docker("volume", "ls", "-q", "--filter", $"name={app.ContainerName}").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal).ToArray();

    private static string StartOf(string container) => Docker("inspect", "--format", "{{.State.StartedAt}} {{.Id}}", container).Output.Trim();

    [Fact]
    public async Task AnApp_KeepsItsDataFromVersionToVersion_AndItsDatabaseIsLeftAlone()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        var made = await MadeAsync(app);
        var started = StartOf(app.DatabaseContainer);

        made.Output.ShouldContain("Made a new, empty database");

        var first = await app.DeployAsync(new DockerfileRecipe(), App(), "1.0.0");
        first.ExitCode.ShouldBe(0, first.Describe("the first version"));

        app.KnownDatabase = $"{app.DatabaseContainer}-data";
        (await MadeAsync(app)).Output.ShouldNotContain("Made a new");

        var second = await app.DeployAsync(new DockerfileRecipe(), App(), "1.1.0");
        second.ExitCode.ShouldBe(0, second.Describe("the second version"));

        // Each version starts twice: once to be checked and once to go online.
        (await app.GetAsync("/")).Trim().ShouldBe("4");
        StartOf(app.DatabaseContainer).ShouldBe(started, "publishing never interrupts the database");
        VolumesOf(app).ShouldBe([$"{app.DatabaseContainer}-backups", $"{app.DatabaseContainer}-data"]);
    }

    [Fact]
    public async Task TheDatabase_IsReachedByNobodyElse_AndItsPasswordIsNowhereToBeSeen()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        using var other = NewApp();

        var run = await MadeAsync(app);
        await MadeAsync(other);

        Docker("inspect", "--format", "{{json .NetworkSettings.Ports}} {{json .HostConfig.PortBindings}}", app.DatabaseContainer).Output.ShouldNotContain("HostPort");
        Docker("inspect", app.DatabaseContainer).Output.ShouldNotContain(app.DatabasePassword);
        Docker("logs", app.DatabaseContainer).Output.ShouldNotContain(app.DatabasePassword);
        run.Output.ShouldNotContain(app.DatabasePassword);
        app.FilesHolding(app.DatabasePassword).ShouldBeEmpty("the file with the password goes when it was read");

        var address = Docker("inspect", "--format", "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}", app.DatabaseContainer).Output.Trim();
        Docker("exec", other.DatabaseContainer, "pg_isready", "-t", "3", "-h", address).ExitCode.ShouldNotBe(0, "another app's network ends before it");
    }

    [Fact]
    public async Task TheApp_IsNoAdministrator_AndCannotTouchTheBackups()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        await MadeAsync(app);

        Sql(app, "select rolsuper::text || rolcreaterole::text || rolcreatedb::text || rolreplication::text from pg_roles where rolname = 'app'").ShouldBe("falsefalsefalsefalse");
        Docker("exec", app.DatabaseContainer, "psql", "-h", "127.0.0.1", "-U", "app", "-d", "app", "-c", "copy (select 1) to program 'touch /squid-backups/x'").ExitCode.ShouldNotBe(0);
        Docker("exec", app.DatabaseContainer, "ls", "-A", "/squid-backups").Output.Trim().ShouldBeEmpty();
        Sql(app, "create extension if not exists pgcrypto; create schema mine; create table mine.t (n int); select count(*) from mine.t").ShouldEndWith("0");
    }

    [Theory]
    [InlineData(true, null, PublishFailureCodes.DatabaseFilesGone)]
    [InlineData(false, "web-02", PublishFailureCodes.DatabaseElsewhere)]
    public async Task ADatabaseThatShouldBeThere_IsNeverReplacedByAnEmptyOne(bool known, string elsewhere, string code)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        app.KnownDatabase = known ? $"{app.DatabaseContainer}-data" : null;
        app.DatabaseElsewhere = elsewhere;

        await RefusedAsync(app, code);

        VolumesOf(app).ShouldBeEmpty();
        app.ContainersOf().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnotherPassword_IsSaid_AndChangesNothing()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        await MadeAsync(app);
        Sql(app, "create table t (n int)");
        var started = StartOf(app.DatabaseContainer);

        var right = app.DatabasePassword;
        app.DatabasePassword = "another1";
        await RefusedAsync(app, PublishFailureCodes.DatabasePasswordWrong);

        StartOf(app.DatabaseContainer).ShouldBe(started);
        app.DatabasePassword = right;
        await MadeAsync(app);
        Sql(app, "select count(*) from t").ShouldBe("0");
    }

    [Theory]
    [InlineData("it's")]
    [InlineData("")]
    [InlineData("a'; drop role app; --")]
    public async Task APasswordOfOtherCharacters_IsRefusedBeforeAnythingIsMade(string password)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        app.DatabasePassword = password;

        (await app.RunDatabaseStepAsync(Version)).ExitCode.ShouldNotBe(0);

        VolumesOf(app).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("rm", "-f")]
    [InlineData("stop", "-t60")]
    public async Task AContainerThatWasRemovedOrStopped_ComesBackWithItsData(string command, string option)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        await MadeAsync(app);
        Sql(app, "create table t as select 7 as n");
        Docker(command, option, app.DatabaseContainer).ExitCode.ShouldBe(0);

        await MadeAsync(app);

        Sql(app, "select n from t").ShouldBe("7");
    }

    [Theory]
    [InlineData("volume", 2)]
    [InlineData("network", 2)]
    [InlineData("create", 1)]
    [InlineData("cp", 1)]
    [InlineData("start", 1)]
    [InlineData("exec", 1)]
    public async Task ARunKilledAnywhere_IsPutRightByTheNext(string after, int nth)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        var script = await app.StartDatabaseStepAsync(Version, app.NewShim(s => { s.PauseAfter = after; s.PauseNth = nth; }));

        await script.WaitUntilPausedAsync();
        script.Kill();

        await MadeAsync(app);
        Sql(app, "create table t (n int); select count(*) from t").ShouldEndWith("0");
    }

    [Fact]
    public async Task WhatSomebodyElseMade_IsNotTouched()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        Docker("volume", "create", $"{app.DatabaseContainer}-data").ExitCode.ShouldBe(0);

        var run = await app.RunDatabaseStepAsync(Version);

        run.ExitCode.ShouldNotBe(0);
        run.Output.ShouldContain("that Squid did not make for this app");
        app.ContainersOf().ShouldBeEmpty();
        VolumesOf(app).ShouldBe([$"{app.DatabaseContainer}-data"]);
    }

    [Fact]
    public async Task ADatabase_StaysWithTheVersionItWasMadeWith()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        await MadeAsync(app);
        Docker("rm", "-f", app.DatabaseContainer);

        var run = await app.RunDatabaseStepAsync(Version + 1);

        run.ExitCode.ShouldBe(0, run.Describe("a newer Squid"));
        Sql(app, "show server_version").ShouldStartWith($"{Version}.");
    }

    [Fact]
    public async Task WithoutADatabaseInThisEnvironment_NothingIsMade_AndTheAppStartsAsBefore()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp { Database = string.Empty };
        await MadeAsync(app);

        var run = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("hello"));

        run.ExitCode.ShouldBe(0, run.Describe("the app"));
        VolumesOf(app).ShouldBeEmpty();
        app.ContainersOf().ShouldBe([app.ContainerName]);
        app.Inspect("{{range $name, $_ := .NetworkSettings.Networks}}{{$name}} {{end}}").Trim().ShouldBe("bridge");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveryPartOfAnApp_ReachesIt_AlsoWhenOnlyOneIsLeft(bool withWorker)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        app.Parts = withWorker ? [new AppPart { Name = "web", Public = true, Port = 8080 }, new AppPart { Name = "worker", Command = "sh -c \"psql $DATABASE_URL -c 'create table worked (n int)'; sleep 600\"" }] : [];
        await MadeAsync(app);

        var run = await app.DeployAsync(new DockerfileRecipe(), App());

        run.ExitCode.ShouldBe(0, run.Describe("the app"));
        (await app.GetAsync("/")).Trim().ShouldBe("2");
        Sql(app, "select count(*) from pg_tables where tablename = 'worked'").ShouldBe(withWorker ? "1" : "0");
        app.IsRunning(app.DatabaseContainer).ShouldBeTrue();
    }
}
