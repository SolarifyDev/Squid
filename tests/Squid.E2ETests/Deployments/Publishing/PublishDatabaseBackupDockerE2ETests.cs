using System.Linq;
using Shouldly;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.Publishing.Databases;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Core.Settings.Publishing;
using Squid.Message.Models.Apps;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>Backing up and restoring an app's database with the scripts a server gets. Fidelity tier: HIGH, see <see cref="PublishRecipeDockerTest"/>. A backup is only one that was restored.</summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public class PublishDatabaseBackupDockerE2ETests : PublishDatabaseDockerTest
{
    private static AppDatabaseSetting Setting() => new() { SpareMegabytes = 1, Steady = TimeSpan.FromSeconds(3), WaitForApp = TimeSpan.FromSeconds(12) };

    private static ServerVolume VolumeOf(PublishedApp app) => new() { Volume = $"{app.DatabaseContainer}-data", ProjectId = app.ProjectId, EnvironmentId = app.EnvironmentId };

    private static string File(int number) => $"20261229-0315{number:00}-{number}.dump";

    /// <summary>Docker does it, and then something happens. What is done is a line of bash that knows the container as <c>$DB</c>.</summary>
    private static string After(PublishedApp app, string command, string then) => $"DB={app.DatabaseContainer}\ndocker() {{ local code=0; command docker \"$@\" || code=$?; if [[ \"$*\" == *'{command}'* ]]; then {then}; fi; return $code; }}\n";

    private static async Task<(ScriptRun Run, ParsedServiceMessage Answer)> RunScriptAsync(PublishedApp app, string script, string before = "")
    {
        var path = Path.Combine(app.Root, $"look-after-{Guid.NewGuid():N}.sh");
        await System.IO.File.WriteAllTextAsync(path, before + script);

        var run = Run("/bin/bash", [path], null, TimeSpan.FromMinutes(5), app.Root);

        return (run, new ServiceMessageParser().ParseMessages(run.Output.Split('\n')).LastOrDefault(m => m.Verb == "databaseAnswer"));
    }

    // A tenth of the disk stays free, which the machine that runs the tests may not have.
    private static string OnAnyDisk(string script)
    {
        const string rule = "spare=$((total / 10))";
        script.ShouldContain(rule);

        return script.Replace(rule, "spare=0");
    }

    private static Task<(ScriptRun Run, ParsedServiceMessage Answer)> BackUpAsync(PublishedApp app, int number, string before = "", AppDatabaseSetting setting = null) => RunScriptAsync(app, OnAnyDisk(DatabaseOnServer.BackupScript(VolumeOf(app), File(number), setting ?? Setting())), before);

    private static Task<(ScriptRun Run, ParsedServiceMessage Answer)> RestoreAsync(PublishedApp app, int from, int number, string before = "") => RunScriptAsync(app, OnAnyDisk(DatabaseOnServer.RestoreScript(VolumeOf(app), File(from), File(number), Setting())), before);

    private static void ShouldBeDone((ScriptRun Run, ParsedServiceMessage Answer) result) => result.Answer.ShouldNotBeNull(result.Run.Describe("no answer")).GetAttribute("state").ShouldBe("done", result.Run.Describe("it must go well"));

    private static void ShouldBeRefused((ScriptRun Run, ParsedServiceMessage Answer) result, string code)
    {
        result.Run.ExitCode.ShouldBe(0, result.Run.Describe("a known reason is an answer"));
        result.Answer.ShouldNotBeNull(result.Run.Describe("no answer")).GetAttribute("code").ShouldBe(code, result.Run.Describe("the reason"));
    }

    private static string[] BackupsOf(PublishedApp app) => InDatabase(app, "ls -A /squid-backups").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string InDatabase(PublishedApp app, string command)
    {
        var run = Docker("exec", app.DatabaseContainer, "sh", "-c", command);

        run.ExitCode.ShouldBe(0, run.Describe(command));

        return run.Output;
    }

    private static string DatabasesOf(PublishedApp app) => Sql(app, "select string_agg(datname, ',' order by datname) from pg_database where datname like 'app%'", "postgres", "postgres");

    private static async Task<PublishedApp> WithNotesAsync(params string[] notes)
    {
        var app = NewApp();

        await MadeAsync(app);
        Sql(app, "create extension pgcrypto; create table notes (id serial primary key, body text not null unique); create view newest as select max(id) as id from notes");
        foreach (var note in notes) Write(app, note);

        return app;
    }

    private static void Write(PublishedApp app, string note) => Sql(app, $"insert into notes (body) values ('{note}')");

    private static string NotesOf(PublishedApp app, string database = "app") => Sql(app, "select coalesce(string_agg(body, ',' order by id), '') from notes", database);

    [Fact]
    public async Task ARestore_BringsBackWhatWasThere_AndLosesNothingOfNow()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = await WithNotesAsync("one", "two");
        ShouldBeDone(await BackUpAsync(app, 1));
        Sql(app, "delete from notes where body = 'one'");
        Write(app, "three");

        var restored = await RestoreAsync(app, from: 1, number: 2);

        ShouldBeDone(restored);
        restored.Answer.GetAttribute("saved").ShouldBe(File(2));
        NotesOf(app).ShouldBe("one,two");
        NotesOf(app, "app_before").ShouldBe("two,three");
        DatabasesOf(app).ShouldBe("app,app_before");
        BackupsOf(app).ShouldBe([File(1), File(2)]);

        Write(app, "four");
        Sql(app, "select id from newest").ShouldBe("3", "the counter goes on, too");
        Sql(app, "select string_agg(distinct tableowner, ',') from pg_tables where schemaname = 'public'").ShouldBe("app");

        // The wrong one was chosen: what was there before the first restore is a backup like any other.
        ShouldBeDone(await RestoreAsync(app, from: 2, number: 3));
        NotesOf(app).ShouldBe("two,three");
        NotesOf(app, "app_before").ShouldBe("one,two,four");
    }

    [Fact]
    public async Task ARunningApp_FindsTheRestoredData_WithoutBeingTouched()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        await MadeAsync(app);
        ShouldBeDone(await BackUpAsync(app, 1));
        (await app.DeployAsync(new DockerfileRecipe(), App())).ExitCode.ShouldBe(0);
        var started = StartOf(app.ContainerName);

        ShouldBeDone(await RestoreAsync(app, from: 1, number: 2));

        StartOf(app.ContainerName).ShouldBe(started);
        DatabasesOf(app).ShouldBe("app,app_before");
    }

    [Fact]
    public async Task ABackup_IsNeverWrittenOver()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = await WithNotesAsync("one");
        ShouldBeDone(await BackUpAsync(app, 1));
        Write(app, "two");

        ShouldBeRefused(await BackUpAsync(app, 1), AppDatabaseProblems.BackupFailed);
        ShouldBeDone(await RestoreAsync(app, from: 1, number: 1));

        NotesOf(app).ShouldBe("one", "the backup is still the one that was asked for");
        NotesOf(app, "app_before").ShouldBe("one,two");
    }

    // It has the data of before again, and the tables it needs.
    [Fact]
    public async Task AnAppThatCannotLiveWithTheOldData_GetsItsOwnBack()
    {
        if (!DockerHost.IsUsable()) return;

        const string needsItsTable = "psql -qtA \"$DATABASE_URL\" -c 'select n from needed' > /shown || exit 1; (while psql -qtA \"$DATABASE_URL\" -c 'select n from needed' >/dev/null; do sleep 1; done; kill 1) & exec nc -lk -p 8080 -e /answer";
        using var app = NewApp();
        await MadeAsync(app);
        ShouldBeDone(await BackUpAsync(app, 1));
        Sql(app, "create table needed (n int); insert into needed values (7)");
        (await app.DeployAsync(new DockerfileRecipe(), [("app/Dockerfile", $"FROM {Client}\nCOPY --chmod=755 answer /answer\nEXPOSE 8080\nENTRYPOINT []\nCMD {Shell(needsItsTable)}\n"), ("app/answer", Answer)])).ExitCode.ShouldBe(0);

        var restored = await RestoreAsync(app, from: 1, number: 2);

        ShouldBeRefused(restored, AppDatabaseProblems.AppNotWell);
        Sql(app, "select n from needed").ShouldBe("7");
        DatabasesOf(app).ShouldBe("app");
    }

    // Where a dump is cut off: at its start, inside its list of contents, inside the data, just before its end.
    [Theory]
    [InlineData("0")]
    [InlineData("200")]
    [InlineData("size / 2")]
    [InlineData("size - 1")]
    public async Task ADumpThatIsNotComplete_IsNoBackup_AndCostsNoOther(string left)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = await WithNotesAsync("one");
        Sql(app, "insert into notes (body) select gen_random_uuid()::text from generate_series(1, 20000)");
        ShouldBeDone(await BackUpAsync(app, 1));

        var cut = After(app, "pg_dump", $"command docker exec \"$DB\" sh -c 'f=/squid-backups/{File(2)}.partial; size=$(stat -c %s $f); truncate -s $(({left})) $f'");
        var keepsOne = Setting();
        keepsOne.BackupsKept = 1;

        ShouldBeRefused(await BackUpAsync(app, 2, cut, keepsOne), AppDatabaseProblems.BackupFailed);
        BackupsOf(app).ShouldContain(File(1));
        BackupsOf(app).ShouldNotContain(File(2));

        ShouldBeDone(await BackUpAsync(app, 3, setting: keepsOne));
        BackupsOf(app).ShouldBe([File(3)], "what the broken one left goes with the next");
    }

    [Theory]
    [InlineData("size / 2")]
    [InlineData("200")]
    public async Task ABrokenBackup_IsNeverPutInPlace(string left)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = await WithNotesAsync("one");
        Sql(app, "insert into notes (body) select gen_random_uuid()::text from generate_series(1, 20000)");
        ShouldBeDone(await BackUpAsync(app, 1));
        InDatabase(app, $"f=/squid-backups/{File(1)}; size=$(stat -c %s $f); truncate -s $(({left})) $f");
        Write(app, "now");

        ShouldBeRefused(await RestoreAsync(app, from: 1, number: 2), AppDatabaseProblems.RestoreFailed);

        Sql(app, "select count(*) from notes").ShouldBe("20002");
        DatabasesOf(app).ShouldBe("app");
    }

    [Fact]
    public async Task OnlyTheNewestStay_AndTheLastFromBeforeMostOfItWent()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = await WithNotesAsync("one");
        InDatabase(app, "cd /squid-backups && for n in 1 2 3 4 5 6 7 8 9; do size=100; if [ $n -le 3 ]; then size=9000000; fi; head -c $size /dev/zero > 20250101-00000$n-$n.dump; done; touch mine.dump 20250101-000000-1.dump.txt 20250101-000009-9.dump.partial");

        var run = await BackUpAsync(app, 1);

        ShouldBeDone(run);
        run.Answer.GetAttribute("backups").Split('\n').ShouldBe(["20250101-000003-3.dump", "20250101-000004-4.dump", "20250101-000005-5.dump", "20250101-000006-6.dump", "20250101-000007-7.dump", "20250101-000008-8.dump", "20250101-000009-9.dump", File(1)]);
        BackupsOf(app).Where(f => !f.StartsWith("2025") || f.EndsWith(".txt")).ShouldBe([File(1), "20250101-000000-1.dump.txt", "mine.dump"], ignoreOrder: true, "files of somebody else stay");
        BackupsOf(app).ShouldNotContain(f => f.EndsWith(".partial"));
    }

    [Fact]
    public async Task ABackupMuchSmallerThanTheOneBefore_SaysSo()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = await WithNotesAsync();
        Sql(app, "insert into notes (body) select gen_random_uuid()::text from generate_series(1, 20000)");
        var full = await BackUpAsync(app, 1);
        Sql(app, "delete from notes");
        var empty = await BackUpAsync(app, 2);

        full.Answer.GetAttribute("smaller").ShouldBeNullOrEmpty();
        empty.Answer.GetAttribute("smaller").ShouldBe("1");
        long.Parse(full.Answer.GetAttribute("size")).ShouldBeGreaterThan(2 * long.Parse(empty.Answer.GetAttribute("size")));
    }

    [Fact]
    public async Task WithoutRoom_NothingIsWritten_AndNothingGoes()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = await WithNotesAsync("one");
        ShouldBeDone(await BackUpAsync(app, 1));
        var full = Setting();
        (full.SpareMegabytes, full.BackupsKept) = (2_000_000, 1);

        var refused = await BackUpAsync(app, 2, After(app, "pg_dump", "echo DUMPED"), full);

        ShouldBeRefused(refused, AppDatabaseProblems.NoRoom);
        int.Parse(refused.Answer.GetAttribute("needed")).ShouldBeGreaterThanOrEqualTo(2_000_000);
        int.Parse(refused.Answer.GetAttribute("free")).ShouldBeGreaterThan(0);
        refused.Run.Output.ShouldNotContain("DUMPED");
        BackupsOf(app).ShouldBe([File(1)]);
    }

    // On a disk of 100 GB. The setting of the tests asks for 1 MB only, so the tenth is what counts.
    [Theory]
    [InlineData(9, true)]
    [InlineData(11, false)]
    public async Task ATenthOfTheDisk_StaysFree(int freeGigabytes, bool isRefused)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = await WithNotesAsync("one");
        var disk = $"docker() {{ if [[ \"$*\" == *' df '* ]]; then printf 'Filesystem 1024-blocks Used Available Capacity Mounted\\nx %s 1 %s 1%% /\\n' {100 * 1024 * 1024} {freeGigabytes * 1024 * 1024}; else command docker \"$@\"; fi; }}\n";

        var result = await RunScriptAsync(app, DatabaseOnServer.BackupScript(VolumeOf(app), File(1), Setting()), disk);

        if (isRefused) ShouldBeRefused(result, AppDatabaseProblems.NoRoom);
        else ShouldBeDone(result);
        BackupsOf(app).Length.ShouldBe(isRefused ? 0 : 1);
    }

    // Whoever controls the app can leave something in its tables that runs when they are filled again.
    [Fact]
    public async Task WhatADumpRuns_RunsAsTheApp_NeverAsTheAdministrator()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = await WithNotesAsync();
        Sql(app, "create function whoami(text) returns boolean language plpgsql as $$ begin if (select rolsuper from pg_roles where rolname = current_user) then raise exception 'as administrator'; end if; return true; end $$; create table trap (body text check (whoami(body))); insert into trap values ('x')");

        ShouldBeDone(await BackUpAsync(app, 1));
        ShouldBeDone(await RestoreAsync(app, from: 1, number: 2));

        Sql(app, "select count(*) from trap").ShouldBe("1");
    }

    [Fact]
    public async Task ADatabaseThatCannotBeSaved_IsPutAside_ButNeverTwice()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = await WithNotesAsync("one");
        ShouldBeDone(await BackUpAsync(app, 1));
        Write(app, "two");
        var broken = $"docker() {{ if [[ \"$*\" == *'exec pg_dump'* ]]; then return 1; fi; command docker \"$@\"; }}\n";

        var first = await RestoreAsync(app, from: 1, number: 2, before: broken);
        ShouldBeDone(first);
        first.Answer.GetAttribute("saved").ShouldBeNullOrEmpty();
        NotesOf(app, "app_before").ShouldBe("one,two");

        ShouldBeRefused(await RestoreAsync(app, from: 1, number: 3, before: broken), AppDatabaseProblems.BackupFailed);
        NotesOf(app, "app_before").ShouldBe("one,two", "it is nowhere else");
    }

    [Fact]
    public async Task OnlyARunningDatabaseOfThisApp_IsTouched()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = await WithNotesAsync("one");
        using var other = NewApp();

        ShouldBeRefused(await RestoreAsync(app, from: 1, number: 2), AppDatabaseProblems.BackupGone);
        ShouldBeRefused(await BackUpAsync(other, 1), AppDatabaseProblems.DatabaseNotThere);

        var foreign = VolumeOf(app);
        foreign.ProjectId++;
        ShouldBeRefused(await RunScriptAsync(app, DatabaseOnServer.BackupScript(foreign, File(1), Setting())), AppDatabaseProblems.DatabaseNotThere);
        BackupsOf(app).ShouldBeEmpty();

        Docker("stop", app.DatabaseContainer).ExitCode.ShouldBe(0);
        ShouldBeRefused(await BackUpAsync(app, 1), AppDatabaseProblems.DatabaseNotRunning);
    }
}
