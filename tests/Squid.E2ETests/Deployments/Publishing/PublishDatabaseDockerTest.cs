using System.Linq;
using Shouldly;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Message.Models.Publishing;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>An app with a database. On GitHub with the PostgreSQL a new database really gets; a developer's machine that has only an older one uses that.</summary>
public abstract class PublishDatabaseDockerTest : PublishRecipeDockerTest
{
    protected static readonly int Version = OnThisMachine();

    // Counts its starts in the database, and shows the number and what it was given.
    protected const string CountsInTheDatabase = "psql -q \"$DATABASE_URL\" -c 'create table if not exists starts (at timestamptz default now())' -c 'insert into starts default values' && psql -tA \"$DATABASE_URL\" -c 'select count(*) from starts' > /shown; exec nc -lk -p 8080 -e /answer";

    protected static readonly string Client = $"postgres:{Version}-alpine";

    protected static int OnThisMachine()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" || HasImage(AppDatabase.Version) || !HasImage(16)) return AppDatabase.Version;

        return 16;
    }

    protected static bool HasImage(int version) => DockerHost.IsUsable() && Docker("image", "inspect", $"postgres:{version}-alpine").ExitCode == 0;

    protected static ScriptRun Docker(params string[] arguments) => Run("docker", arguments, null, TimeSpan.FromSeconds(90));

    protected static PublishedApp NewApp() => WithConnection(new PublishedApp { Database = AppDatabaseKinds.PostgreSql });

    // As the deployment does: the variable names the password's variable, which is filled in when the script is given its file.
    protected static PublishedApp WithConnection(PublishedApp app)
    {
        app.Variables = DatabaseConnection.For(DatabaseConnection.UsualVariable).ToDictionary(v => v.Name, v => v.Value.Replace("#{" + AppDatabase.PasswordVariable + "}", app.DatabasePassword));

        return app;
    }

    protected const string Answer = "#!/bin/sh\nwhile IFS= read -r line && [ \"${line%?}\" ]; do :; done\nprintf 'HTTP/1.1 200 OK\\r\\nContent-Length: %s\\r\\nConnection: close\\r\\n\\r\\n' \"$(wc -c < /shown)\"\ncat /shown\n";

    protected static (string Path, string Content)[] App() => [("app/Dockerfile", $"FROM {Client}\nCOPY --chmod=755 answer /answer\nEXPOSE 8080\nENTRYPOINT []\nCMD {Shell(CountsInTheDatabase)}\n"), ("app/answer", Answer)];

    protected static async Task<ScriptRun> MadeAsync(PublishedApp app)
    {
        var run = await app.RunDatabaseStepAsync(Version);

        run.ExitCode.ShouldBe(0, run.Describe("the database must be there"));

        return run;
    }

    protected static async Task<ScriptRun> RefusedAsync(PublishedApp app, string code)
    {
        var run = await app.RunDatabaseStepAsync(Version);

        run.ExitCode.ShouldNotBe(0, run.Describe("it must be refused"));
        Outcome(run).FailureCode.ShouldBe(code, run.Describe("the reason"));

        return run;
    }

    protected static string Sql(PublishedApp app, string statement, string database = "app", string user = "app")
    {
        var run = Docker("exec", app.DatabaseContainer, "psql", "-h", "127.0.0.1", "-U", user, "-d", database, "-tA", "-c", statement);

        run.ExitCode.ShouldBe(0, run.Describe(statement));

        return run.Output.Trim();
    }

    protected static string[] VolumesOf(PublishedApp app) => Docker("volume", "ls", "-q", "--filter", $"name={app.ContainerName}").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal).ToArray();

    protected static string StartOf(string container) => Docker("inspect", "--format", "{{.State.StartedAt}} {{.Id}}", container).Output.Trim();

    // ── Looking after it ──

    protected static ServerVolume VolumeOf(PublishedApp app) => new() { Volume = $"{app.DatabaseContainer}-data", ProjectId = app.ProjectId, EnvironmentId = app.EnvironmentId };

    /// <summary>Docker does it, and then something happens. What is done is a line of bash that knows the container as <c>$DB</c>.</summary>
    protected static string After(PublishedApp app, string command, string then) => $"DB={app.DatabaseContainer}\ndocker() {{ local code=0; command docker \"$@\" || code=$?; if [[ \"$*\" == *'{command}'* ]]; then {then}; fi; return $code; }}\n";

    protected static async Task<(ScriptRun Run, ParsedServiceMessage Answer)> RunScriptAsync(PublishedApp app, string script, string before = "")
    {
        var path = Path.Combine(app.Root, $"look-after-{Guid.NewGuid():N}.sh");
        await File.WriteAllTextAsync(path, before + script);

        var run = Run("/bin/bash", [path], null, TimeSpan.FromMinutes(5), app.Root);

        return (run, new ServiceMessageParser().ParseMessages(run.Output.Split('\n')).LastOrDefault(m => m.Verb == "databaseAnswer"));
    }

    protected static void ShouldBeDone((ScriptRun Run, ParsedServiceMessage Answer) result) => result.Answer.ShouldNotBeNull(result.Run.Describe("no answer")).GetAttribute("state").ShouldBe("done", result.Run.Describe("it must go well"));

    protected static void ShouldBeRefused((ScriptRun Run, ParsedServiceMessage Answer) result, string code)
    {
        result.Run.ExitCode.ShouldBe(0, result.Run.Describe("a known reason is an answer"));
        result.Answer.ShouldNotBeNull(result.Run.Describe("no answer")).GetAttribute("code").ShouldBe(code, result.Run.Describe("the reason"));
    }
}
