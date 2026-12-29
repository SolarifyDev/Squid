using Squid.Core.Services.Publishing.AppDockerfiles;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>Projects without a Dockerfile, built with the one their app was given, on both of Docker's builders. See <see cref="PublishRecipeDockerTest"/> for the tier.</summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public class PublishRecipeAppDockerfileDockerE2ETests : PublishRecipeDockerTest
{
    // A text is only taken with a version in it.
    private const string Image = $"{BuiltImage}:1.36";

    // Every file the build was sent is put on the page, so that a test sees what reached it.
    private const string Text = $"FROM {Image}\nWORKDIR /src\nCOPY . .\nRUN mkdir /www && find . -type f | sort > /www/index.html\nEXPOSE 8080\nCMD [\"httpd\", \"-f\", \"-p\", \"8080\", \"-h\", \"/www\"]\n";

    private const string NamesPort = $"FROM {Image}\nRUN mkdir /www && echo up > /www/index.html\nEXPOSE 8080\nCMD httpd -f -p $PORT -h /www\n";

    private static string ShaOf(string text) => new AppDockerfileCheck().Check(text).Sha256;

    private static string Says(string page) => $"FROM {Image}\nRUN mkdir /www && echo '{page}' > /www/index.html\nEXPOSE 8080\nCMD [\"httpd\", \"-f\", \"-p\", \"8080\", \"-h\", \"/www\"]\n";

    // Publishing would refuse a text with a problem, and nothing else here would say so.
    [Fact]
    public void TheTextsOfTheseTests_AreTaken() => new[] { Text, Says("x"), NamesPort }.ShouldAllBe(t => new AppDockerfileCheck().Check(t).Problems.Count == 0);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AProjectWithoutADockerfile_GoesOnline_WithoutWhatIsPrivateOrLeftOut(bool buildKit)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp { Dockerfile = Text };
        (string, string)[] files = [("app/main.txt", "x"), ("app/docs/notes.txt", "x"), ("app/.env", "SECRET=private-1\n"), ("app/.env.local", "SECRET=private-2\n"), ("app/.dockerignore", "docs\n!**/.env.local\n")];

        var ended = await (await app.StartAsync(new DockerfileRecipe(), files, app.NewShim(s => s.BuildKit = buildKit))).WaitForExitAsync();

        ended.ExitCode.ShouldBe(0, ended.Describe("the app must be built and answer"));
        ended.Output.ShouldContain($"the one this app was given is built (SHA-256 {ShaOf(Text)})");
        (await app.GetAsync("/")).ShouldSatisfyAllConditions(p => p.ShouldContain("main.txt"), p => p.ShouldNotContain("notes.txt"), p => p.ShouldNotContain(".env.local"));
        app.FilesHolding("private-1").ShouldBeEmpty("the extracted project must not keep it either");
    }

    [Fact]
    public async Task ACorrectedText_IsBuilt_AndGoingBackBuildsTheOldOne()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();
        (string, string)[] files = [("app/main.txt", "x")];

        foreach (var (version, page) in new[] { ("1.0.0", "one"), ("1.0.1", "two"), ("1.0.0", "one") })
        {
            app.Dockerfile = Says(page);

            var ended = await app.DeployAsync(new DockerfileRecipe(), files, version);

            ended.ExitCode.ShouldBe(0, ended.Describe($"{version} must be built and answer"));
            Outcome(ended).Port.ShouldBe(app.HostPort, "a server reads the result also with what it does not know in it");
            (await app.GetAsync("/")).ShouldContain(page);
        }
    }

    // Nothing in such a text changes with the request, so Docker's own cache would give the old layers back.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABuildThatIsAskedForAgain_RunsEveryStepAnew(bool buildKit)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp { Dockerfile = $"FROM {Image}\nRUN mkdir /www && head -c 8 /dev/urandom | od -An -tx1 > /www/index.html\nEXPOSE 8080\nCMD [\"httpd\", \"-f\", \"-p\", \"8080\", \"-h\", \"/www\"]\n" };
        var pages = new List<string>();

        foreach (var again in new[] { null, "1.0.0 00aa", null })
        {
            app.BuildAgain = again;
            var ended = await (await app.StartAsync(new DockerfileRecipe(), [("app/main.txt", "x")], app.NewShim(s => s.BuildKit = buildKit), "1.0.0")).WaitForExitAsync();

            ended.ExitCode.ShouldBe(0, ended.Describe($"asked for with '{again}'"));
            pages.Add(await app.GetAsync("/"));
        }

        pages[1].ShouldNotBe(pages[0]);
        pages[2].ShouldBe(pages[1]);
    }

    // What a build downloads can be newer and broken. The version that is online goes on running, and has to be the one that a changed setting, or going back later, starts again.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AnImageBuiltAgain_ThatNeverCameOnline_IsNotUsedByTheNextPublish(bool buildKit, bool anotherVersionBetween)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp { Dockerfile = $"FROM {Image}\nRUN mkdir /www && head -c 8 /dev/urandom | od -An -tx1 > /www/index.html\nEXPOSE 8080\nCMD [\"httpd\", \"-f\", \"-p\", \"8080\", \"-h\", \"/www\"]\n" };

        async Task<ScriptRun> PublishAsync(string version, string again = null, int? port = null)
        {
            (app.BuildAgain, app.ContainerPort) = (again, port);

            return await (await app.StartAsync(new DockerfileRecipe(), [("app/main.txt", "x")], app.NewShim(s => s.BuildKit = buildKit), version)).WaitForExitAsync();
        }

        async Task PublishedAsync(string version, string again = null)
        {
            var ended = await PublishAsync(version, again);
            ended.ExitCode.ShouldBe(0, ended.Describe($"{version}, asked for with '{again}'"));
        }

        await PublishedAsync("1.0.0");
        var working = await app.GetAsync("/");

        // Nothing listens on that port, so the new image does not come online.
        var failed = await PublishAsync("1.0.0", "1.0.0 00aa", port: 9999);
        failed.ExitCode.ShouldNotBe(0);
        failed.Output.ShouldContain("anew, as asked");
        (await app.GetAsync("/")).ShouldBe(working);

        if (anotherVersionBetween) await PublishedAsync("2.0.0");
        await PublishedAsync("1.0.0");
        (await app.GetAsync("/")).ShouldBe(working);
    }

    // The second try of the same request, as when the port is repaired, starts the image that was just built.
    [Fact]
    public async Task ASecondTryOfTheRequest_UsesTheImageJustBuilt()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp { Dockerfile = Says("up") };
        (await app.DeployAsync(new DockerfileRecipe(), [("app/main.txt", "x")], "1.0.0")).ExitCode.ShouldBe(0);

        (app.BuildAgain, app.ContainerPort) = ("1.0.0 00aa", 9999);
        (await app.DeployAsync(new DockerfileRecipe(), [("app/main.txt", "x")], "1.0.0")).ExitCode.ShouldNotBe(0);

        app.ContainerPort = 8080;
        var second = await app.DeployAsync(new DockerfileRecipe(), [("app/main.txt", "x")], "1.0.0");

        second.ExitCode.ShouldBe(0, second.Describe("the second try"));
        second.Output.ShouldContain("built here before");
        app.Inspect("{{index .Config.Labels \"squid.build-again\"}}").Trim().ShouldBe("00aa");
    }

    [Fact]
    public async Task ADockerfileOfTheProject_IsBuiltInstead_AndTheRunSaysSo()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp { Dockerfile = Says("given") };

        var ended = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("the project's own"));

        ended.ExitCode.ShouldBe(0, ended.Describe("the project's own Dockerfile must be built"));
        ended.Output.ShouldContain($"(SHA-256 {ShaOf(app.Dockerfile)}) is kept and not used");
        (await app.GetAsync("/")).ShouldContain("the project's own");
    }

    // Built and used again: each time the app has to be told its port.
    [Fact]
    public async Task ATextThatNamesPort_GetsIt_AlsoWhenTheImageWasThere()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp { Dockerfile = NamesPort };

        for (var i = 0; i < 2; i++)
        {
            var ended = await app.DeployAsync(new DockerfileRecipe(), [("app/main.txt", "x")]);

            ended.ExitCode.ShouldBe(0, ended.Describe("the app must answer on the port it was given"));
            app.EnvironmentOfTheApp()["PORT"].ShouldBe("8080");
        }
    }
}
