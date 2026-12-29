using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Inspectors;
using Squid.Core.Services.Publishing.Inspectors.Compose;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Core.VariableSubstitution;
using Squid.Message.Models.Publishing;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>What a published app gets, and what it leaves on the server. Fidelity tier: HIGH, see <see cref="PublishRecipeDockerTest"/>.</summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public class PublishRecipeDockerE2ETests : PublishRecipeDockerTest
{
    [Fact]
    public async Task StaticSite_FromARealWrappedArchive_IsServedOnTheHostPort()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        await app.UseServerImageAsync();

        var run = await app.DeployAsync(new StaticSiteRecipe(), [("mysite/dist/index.html", "<h1>hello from the static site</h1>"), ("mysite/dist/about.html", "about")]);

        run.ExitCode.ShouldBe(0, run.Describe($"the static site deploy should succeed; inspect with: docker ps -a --filter name={app.ContainerName}"));
        (await app.GetAsync("/")).ShouldBe("<h1>hello from the static site</h1>");
        (await app.GetAsync("/about.html")).ShouldBe("about");
        app.ContainersOf().ShouldBe([app.ContainerName], "only the live container may remain: no candidate, no previous");
    }

    [Fact]
    public async Task DockerfileApp_IsBuiltFromTheArchive_AndServed_OnTheHostPort()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var run = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"));

        run.ExitCode.ShouldBe(0, run.Describe($"the Dockerfile app deploy should succeed; inspect with: docker ps -a --filter name={app.ContainerName}"));
        (await app.GetAsync("/")).ShouldBe("version-one");
        app.ContainersOf().ShouldBe([app.ContainerName]);
        app.ImageTags().ShouldContain("1.0.0", "the image is tagged with the release number");
    }

    [Fact]
    public async Task SecondVersion_ReplacesTheFirst_OnTheSamePort_AndLeavesNoOldContainer()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        var second = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two"), version: "2.0.0");

        second.ExitCode.ShouldBe(0, second.Describe("the second version should replace the first"));
        (await app.GetAsync("/")).ShouldBe("version-two");
        app.ContainersOf().ShouldBe([app.ContainerName], "the previous container must be removed once the new one is healthy");
    }

    [Theory]
    [InlineData(null, null, null, "PORT=8080")]
    [InlineData(9000, null, null, "PORT=9000")]
    [InlineData(null, "LEVEL", "info", "PORT=8080")]
    [InlineData(null, "PORT", "1234", "PORT=1234")]
    [InlineData(null, "PORT", "", "PORT=")]
    [InlineData(null, "Port", "1234", "Port=1234")]
    [InlineData(null, "port", "12\n34", "port=12\n34")]
    public async Task AnAppThatNamesPort_IsToldWhereToListen_UnlessItWasGivenOne(int? asked, string name, string value, params string[] expected)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp { ContainerPort = asked };

        if (name != null) app.Variables = new() { [name] = value };

        // Where nobody gave a port the page only answers when the app got the published one.
        var given = string.Equals(name, "PORT", StringComparison.OrdinalIgnoreCase);
        var files = PublishedApp.DockerfileApp("version-one", $"[\"sh\",\"-c\",\"exec httpd -f -p {(given ? "8080" : "$PORT")} -h /www\"]");

        var run = await app.DeployAsync(new DockerfileRecipe(), files);

        run.ExitCode.ShouldBe(0, run.Describe("the app listens on the port that is published"));
        (await app.GetAsync("/")).ShouldBe("version-one");
        System.Text.Json.JsonSerializer.Deserialize<string[]>(app.Inspect("{{json .Config.Env}}")).Where(v => v.StartsWith("port=", StringComparison.OrdinalIgnoreCase)).ShouldBe(expected, ignoreOrder: true);
    }

    // One server on the published port and one behind it on PORT, as nginx in front of Node: given the published port, the second one would take it from the first.
    private const string TwoServers = "[\"sh\",\"-c\",\"mkdir -p /api && echo behind > /api/index.html && httpd -p $PORT -h /api && exec httpd -f -p 8080 -h /www\"]";

    [Theory]
    [InlineData("FROM {0}\nENV PORT=3000\n", null, "3000")]
    [InlineData("FROM {0} AS base\nENV PORT=3000\nFROM base\n", null, "3000")]
    [InlineData("FROM {0}\nENV PORT=3000\n", "4000", "4000")]
    public async Task APortTheImageSets_StaysThatOfTheProject_UnlessAPersonGaveOne(string start, string given, string expected)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        if (given != null) app.Variables = new() { ["PORT"] = given };

        var run = await app.DeployAsync(new DockerfileRecipe(), WithStart(start, TwoServers));

        run.ExitCode.ShouldBe(0, run.Describe("an image with two servers works as it did"));
        run.Output.ShouldContain("The image sets PORT itself");
        (await app.GetAsync("/")).ShouldBe("version-one");
        Run("docker", ["exec", app.ContainerName, "wget", "-qO-", $"http://127.0.0.1:{expected}/"], null, TimeSpan.FromSeconds(30)).Output.Trim().ShouldBe("behind");
        PortsOf(app).ShouldBe([$"PORT={expected}"]);
    }

    [Fact]
    public async Task APortOnlyAnEarlierStageSets_IsNotThatOfTheImage()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var run = await app.DeployAsync(new DockerfileRecipe(), WithStart("FROM {0} AS build\nENV PORT=3000\nFROM {0}\nENV NAME=\"a PORT=1\"\n", "[\"sh\",\"-c\",\"exec httpd -f -p $PORT -h /www\"]"));

        run.ExitCode.ShouldBe(0, run.Describe("the image has no PORT, so the app is told the published one"));
        PortsOf(app).ShouldBe(["PORT=8080"]);
    }

    [Fact]
    public async Task WhenDockerDoesNotSayWhatTheImageSets_TheAppIsNotToldAPort_AndTheLogSaysSo()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one", "[\"sh\",\"-c\",\"exec httpd -f -p ${PORT:-8080} -h /www\"]"), app.NewShim(s => s.HidesImageEnvironment = true));
        var run = await running.WaitForExitAsync();

        run.ExitCode.ShouldBe(0, run.Describe("not knowing it is no reason to fail"));
        run.Output.ShouldContain("Docker did not say whether the image sets PORT");
        PortsOf(app).ShouldBeEmpty();
    }

    private static (string Path, string Content)[] WithStart(string start, string command)
    {
        var files = PublishedApp.DockerfileApp("version-one", command);

        files[0].Content = files[0].Content.Replace($"FROM {BuiltImage}\n", start.Replace("{0}", BuiltImage));

        return files;
    }

    private static string[] PortsOf(PublishedApp app) => System.Text.Json.JsonSerializer.Deserialize<string[]>(app.Inspect("{{json .Config.Env}}")).Where(v => v.StartsWith("PORT=", StringComparison.Ordinal)).ToArray();

    [Fact]
    public async Task TheAppsVariables_ReachItExactly_AndNowhereElseOnTheHost()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        app.Variables = new Dictionary<string, string>
        {
            ["PLAIN"] = "production",
            ["EMPTY"] = "",
            ["QUOTES"] = "a 'b' \"c\" $HOME `id` \\ # = %s \t ",
            ["UNICODE"] = "中文 🦑",
            ["ConnectionStrings:Default"] = "Host=db;Password=s3cret-dotted",
            ["PRIVATE_KEY"] = "-----BEGIN KEY-----\ns3cret-line\n-----END KEY-----\n",
            ["CARRIAGE"] = "ends with\r",
            ["LONG"] = new string('x', 70_000),
            ["DOCKER_HOST"] = "tcp://127.0.0.1:1",
            ["options"] = "a name\nthe script could use itself",
            ["IMAGE"] = "another\nof these",
            ["GOOGLE_CREDENTIALS"] = "{\n}",
            ["SSH_PRIVATE_KEY"] = "a\nkey"
        };

        var run = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"));

        run.ExitCode.ShouldBe(0, run.Describe("an app with variables should deploy like any other, whatever they are called"));
        app.EnvironmentOfTheApp().Where(v => app.Variables.ContainsKey(v.Key)).ToDictionary().ShouldBe(app.Variables, ignoreOrder: true);

        run.Output.ShouldNotContain("s3cret");
        app.LastScript.ShouldNotContain("s3cret");
        app.LastScript.ShouldNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(app.Variables["ConnectionStrings:Default"])));
        app.FilesHolding("s3cret").ShouldBeEmpty("no file with a value is left behind");
        File.Exists(app.VariablesFile).ShouldBeFalse("the script removes the file the deployment gave it");
        app.Inspect("{{json .Config.Labels}} {{json .Config.Cmd}} {{json .Args}} {{json .Name}}").ShouldNotContain("s3cret");
        app.ImageHistory().ShouldNotContain("s3cret", Case.Sensitive, "the image is built without the variables");
    }

    [Fact]
    public async Task TheAppsVariables_AreNoArgumentOfAnyCommand()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        app.Variables = new Dictionary<string, string> { ["TOKEN"] = "s3cret-token", ["KEY"] = "s3cret\nof two lines" };

        var shim = app.NewShim(_ => { });
        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"), shim);
        var run = await running.WaitForExitAsync();

        run.ExitCode.ShouldBe(0, run.Describe("the deploy should succeed"));
        shim.Arguments.ShouldContain("--env-file /dev/stdin");
        shim.Arguments.ShouldNotContain("s3cret");
        shim.Arguments.ShouldNotContain(Convert.ToBase64String("s3cret-token"u8));
    }

    [Theory]
    [InlineData("KEY-OF.TWO", "line one\nline two", "Rename it")]
    [InlineData("PATH", "line one\nline two", "Rename it")]
    [InlineData("https_proxy", "line one\nline two", "Rename it")]
    [InlineData("DOCKER_CONFIG", "line one\nline two", "Rename it")]
    [InlineData("LD_PRELOAD", "line one\nline two", "Rename it")]
    [InlineData("SQUID_RUN_NAMES", "line one\nline two", "Rename it")]
    [InlineData(null, null, "did not give this script the app's variables")]
    public async Task VariablesThatCannotBePassed_StopTheDeployment_BeforeAnythingIsReplaced(string name, string value, string reason)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        app.Variables = name == null ? [] : new Dictionary<string, string> { [name] = value };
        app.WithoutVariablesFile = name == null;

        var failed = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two"), version: "2.0.0");

        failed.ExitCode.ShouldNotBe(0);
        failed.Output.ShouldContain(reason);
        failed.Output.ShouldNotContain("line two");
        (await app.GetAsync("/")).ShouldBe("version-one", "the running version keeps serving");
    }

    [Fact]
    public async Task AVariableTakenAway_IsGoneFromTheApp_WhetherOthersAreLeftOrNone()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        // Two variables, one of them, an empty file (the project has some, but none for this environment), and an app that has none at all any more.
        Dictionary<string, string>[] given = [new() { ["MODE"] = "a", ["TOKEN"] = "b" }, new() { ["MODE"] = "a" }, new(), null];

        for (var i = 0; i < given.Length; i++)
        {
            app.Variables = given[i];

            var run = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp($"version-{i}"), version: $"1.0.{i}");

            run.ExitCode.ShouldBe(0, run.Describe($"publish {i} should go online"));
            app.EnvironmentOfTheApp().Keys.Where(k => k is "MODE" or "TOKEN").Order().ShouldBe((given[i] ?? []).Keys.Order(), $"publish {i}");
            (await app.GetAsync("/")).ShouldBe($"version-{i}");
        }
    }

    [Fact]
    public async Task GoingBackToAnEarlierVersion_BringsItsOwnVariablesBack()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        foreach (var (value, version) in new[] { ("first", "1.0.0"), ("second", "2.0.0"), ("first", "1.0.0") })
        {
            app.Variables = new Dictionary<string, string> { ["MODE"] = value };

            (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("app"), version)).ExitCode.ShouldBe(0);
            app.EnvironmentOfTheApp()["MODE"].ShouldBe(value);
        }
    }

    [Fact]
    public async Task ASuccessfulDeploy_ReportsThePortItAnswersOn()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var run = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"));

        Outcome(run).Port.ShouldBe(app.HostPort, run.Describe("the script must report where the app answers"));
    }

    [Fact]
    public async Task AnAutomaticPort_IsAFreeOne_AndTheAppKeepsItWithEveryVersion()
    {
        if (!DockerHost.IsUsable()) return;

        using var neighbour = new PublishedApp { AutomaticPort = true };
        using var app = new PublishedApp { AutomaticPort = true };

        // The same ids in another package look for a port from the same place.
        app.ProjectId = neighbour.ProjectId;

        neighbour.HostPort = Outcome(await neighbour.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("neighbour"))).Port!.Value;
        app.HostPort = Outcome(await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).Port!.Value;

        app.HostPort.ShouldNotBe(neighbour.HostPort);
        (await app.GetAsync("/")).ShouldBe("version-one");

        var second = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two"), version: "2.0.0");

        Outcome(second).Port.ShouldBe(app.HostPort, second.Describe("a new version must not move the app to another address"));
        (await app.GetAsync("/")).ShouldBe("version-two");
        (await neighbour.GetAsync("/")).ShouldBe("neighbour");
    }

    public static TheoryData<string> HostileNames => new()
    {
        "Joe's site",
        "x'$(touch PWNED)'",
        "back`touch PWNED`tick",
        "two\nlines; touch PWNED",
        "spaces and \"quotes\" and $HOME"
    };

    [Theory]
    [MemberData(nameof(HostileNames))]
    public async Task AHostileProjectOrEnvironmentNameInTheExtractionPath_NeverExecutes_AndTheDeployWorks(string hostile)
    {
        if (!DockerHost.IsUsable()) return;

        // The extraction folder holds the project and environment names; the deployment hands the script that path through its own variable substitution.
        using var site = new PublishedApp();
        using var docker = new PublishedApp();

        await site.UseServerImageAsync();

        var siteRun = await site.DeployAsync(new StaticSiteRecipe(), [("index.html", "<h1>hostile static</h1>")], installParent: Path.Combine(site.Root, hostile));
        var dockerRun = await docker.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("hostile docker"), installParent: Path.Combine(docker.Root, hostile));

        siteRun.ExitCode.ShouldBe(0, siteRun.Describe("a path with shell syntax in it must not break the static site deploy"));
        dockerRun.ExitCode.ShouldBe(0, dockerRun.Describe("a path with shell syntax in it must not break the Dockerfile deploy"));
        (await site.GetAsync("/")).ShouldBe("<h1>hostile static</h1>");
        (await docker.GetAsync("/")).ShouldBe("hostile docker");
        File.Exists(Path.Combine(site.Root, "PWNED")).ShouldBeFalse("the hostile text ran as a command");
        File.Exists(Path.Combine(docker.Root, "PWNED")).ShouldBeFalse("the hostile text ran as a command");
    }

    [Theory]
    [InlineData("1.0'$(touch PWNED)'")]
    [InlineData("1.0\"; touch PWNED; \"")]
    [InlineData("`touch PWNED`")]
    [InlineData(".leading-dot")]
    [InlineData("-leading-dash")]
    public async Task AHostileReleaseNumber_NeverExecutes_AndTheImageGetsAValidTag(string release)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var run = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("x"), version: release);

        run.ExitCode.ShouldBe(0, run.Describe("a release number with shell syntax in it must not break the deploy"));
        File.Exists(Path.Combine(app.Root, "PWNED")).ShouldBeFalse("the release number ran as a command");

        var tag = app.ImageTags().Single();

        tag.ShouldMatch("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$");
        (await app.GetAsync("/")).ShouldBe("x");
    }

    [Fact]
    public async Task AfterEachSuccessfulSwap_OnlyTheRunningAndThePreviousImageAreKept()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        foreach (var version in new[] { "1.0.0", "2.0.0", "3.0.0" })
            (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp($"content-{version}"), version: version)).ExitCode.ShouldBe(0);

        app.ImageTags().Order().ToArray().ShouldBe(["2.0.0", "3.0.0"], "after three releases the first one's image must be gone, the previous one kept for a rollback");
        (await app.GetAsync("/")).ShouldBe("content-3.0.0");
    }

    [Fact]
    public async Task ScriptWithoutTheDeploymentIds_RefusesToRun()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var run = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("x"), keepIdTokens: true);

        run.ExitCode.ShouldNotBe(0);
        run.Output.ShouldContain("did not give this script", Case.Sensitive, run.Describe("a script whose ids were not substituted must stop before touching docker"));
    }

    [Fact]
    public async Task NoDocker_FailsEarly_WithAClearMessage()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        await app.UseServerImageAsync();

        var run = await app.DeployAsync(new StaticSiteRecipe(), [("index.html", "x")], environmentPath: app.EmptyPathDirectory);

        run.ExitCode.ShouldNotBe(0);
        run.Output.ShouldContain("Docker is required on this target", Case.Sensitive, run.Describe("the failure must say docker is missing, before anything else"));
    }

    // A stopped daemon and a user who may not use it look the same to the script: the docker command is there and "docker info" fails.
    [Fact]
    public async Task ADockerThatDoesNotAnswer_ReportsThat()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();
        var path = app.EmptyPathDirectory;
        var docker = Path.Combine(path, "docker");

        await File.WriteAllTextAsync(docker, "#!/bin/sh\necho 'permission denied while trying to connect to the Docker daemon socket' >&2\nexit 1\n");
        File.SetUnixFileMode(docker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var run = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("x"), environmentPath: path);

        run.ExitCode.ShouldNotBe(0);
        Outcome(run).FailureCode.ShouldBe(PublishFailureCodes.DockerUnreachable, run.Describe("the reason must tell a silent Docker from a missing one"));
    }
}
