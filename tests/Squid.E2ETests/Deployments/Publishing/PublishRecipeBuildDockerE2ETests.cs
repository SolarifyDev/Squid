using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Message.Models.Publishing;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>
/// Projects without a Dockerfile, built with the one Squid writes, on both of Docker's builders where they differ. See <see cref="PublishRecipeDockerTest"/> for the tier. One test installs
/// packages from npm; the others use projects that need none.
/// </summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public class PublishRecipeBuildDockerE2ETests : PublishRecipeDockerTest
{
    private static readonly BuildChoices App = new() { HasBuildScript = true, Start = AppStart.StartScript };
    private static readonly BuildChoices Site = new() { Kind = BuildKind.Site, HasBuildScript = true };

    private const string Server = "const fs = require('fs');\nrequire('http').createServer((q, s) => s.end(fs.readFileSync('seen.txt') + 'RUNS AS ' + process.getuid() + ' ' + (process.env.AT_RUN || ''))).listen(process.env.PORT);\n";

    // Writes down every file the build got with its content, who it runs as and how willing Linux is to end it.
    private const string WriteWhatIsSeen = "const fs = require('fs'), out = ['BUILT AS ' + process.getuid(), 'SCORE ' + fs.readFileSync('/proc/self/oom_score_adj', 'utf8').trim()];\n" +
        "(function walk(d) { for (const e of fs.readdirSync(d, { withFileTypes: true })) { const p = d + '/' + e.name; if (e.isDirectory()) walk(p); else if (!/\\.(js|json)$/.test(p) && !p.endsWith('.dockerignore')) out.push(p + ': ' + fs.readFileSync(p, 'utf8').trim()); } })('.');\n" +
        "fs.writeFileSync('seen.txt', out.join('\\n') + '\\n');\n";

    private static string Package(string build = "node build.js", string start = "node server.js") => System.Text.Json.JsonSerializer.Serialize(new { name = "sample", version = "1.0.0", scripts = new { build, start } });

    private static (string, string)[] SeeingApp(params (string, string)[] more) => [("app/package.json", Package()), ("app/build.js", WriteWhatIsSeen), ("app/server.js", Server), .. more];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnApp_IsBuiltAndRunAsAnOrdinaryUser_WithoutAnythingPrivateOfTheProject(bool buildKit)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp { Variables = new() { ["AT_RUN"] = "given-when-it-runs" } };

        var files = SeeingApp(
            ("app/.env", "VITE_API=https://api.example\nSECRET_ONE=private-1\nVITE_TWO=two\rSECRET_TWO=private-2\n"),
            ("app/.env.local", "SECRET_THREE=private-3\n"),
            ("app/.env.staging", "SECRET_FOUR=private-4\n"),
            ("app/packages/a/.env", "SECRET_FIVE=private-5\n"),
            ("app/packages/a/.npmrc", "//registry.example/:_authToken=private-6\n"),
            ("app/.npmrc", "legacy-peer-deps=true\n//registry.example/:_authToken=private-7\n"),
            ("app/.git/config", "url = https://private-8@example"),
            ("app/node_modules/old/readme.txt", "private-9"),
            ("app/.dockerignore", "!**\n"),
            ("app/Dockerfile.dockerignore", "!**\n"),
            ("app/packages/a/.dockerignore", "!**\n"),
            ("app/notes.txt", "a file like any other"));
        var ended = await (await app.StartAsync(new ChosenBuild(App), files, app.NewShim(s => s.BuildKit = buildKit))).WaitForExitAsync();

        ended.ExitCode.ShouldBe(0, ended.Describe("the app must be built and answer"));

        var page = await app.GetAsync("/");

        page.ShouldSatisfyAllConditions(
            () => page.ShouldContain("BUILT AS 1000"),
            () => page.ShouldContain("RUNS AS 1000 given-when-it-runs"),
            () => page.ShouldContain("SCORE 1000", Case.Sensitive, "Linux must take the build before an app that is running"),
            () => page.ShouldContain("./.env: VITE_API=https://api.example\nVITE_TWO=two"),
            () => page.ShouldContain("./.npmrc: legacy-peer-deps=true"),
            () => page.ShouldContain("./notes.txt: a file like any other"),
            () => page.ShouldNotContain("private-"));
        app.ImageHistory().ShouldNotContain("given-when-it-runs");
        FilesOfTheApp(app).ShouldContain("server.js");
        FilesOfTheApp(app).Intersect([".env", ".env.local", ".npmrc"]).ShouldBeEmpty("what only the build needs is not part of the app");
        app.FilesHolding("private-1").ShouldBeEmpty("the extracted project must not keep it either");
    }

    [Fact]
    public async Task AFileThatIsALink_IsNeitherReadNorWrittenThrough()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var outside = Path.Combine(app.Root, "outside.txt");
        const string content = "VITE_FROM_OUTSIDE=private-10\n";

        await File.WriteAllTextAsync(outside, content);

        app.AfterExtraction = folder =>
        {
            foreach (var name in new[] { ".env", ".npmrc", ".dockerignore", "bunfig.toml" }) File.CreateSymbolicLink(Path.Combine(folder, "app", name), outside);
        };

        var ended = await app.DeployAsync(new ChosenBuild(App), SeeingApp());

        ended.ExitCode.ShouldBe(0, ended.Describe("links are left out, the app is built all the same"));
        (await app.GetAsync("/")).ShouldNotContain("private-10");
        (await File.ReadAllTextAsync(outside)).ShouldBe(content);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GoingBack_UsesTheImageThatWasKept_AndLeftoversDoNotGrow(bool buildKit)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        // The files are the same each time and what is built from them is not, as with a site that fetches its content: a new version is built anew, one that comes back is not.
        const string build = "require('fs').writeFileSync('seen.txt', 'built at ' + process.hrtime.bigint() + '\\n');";
        (string, string)[] files = [("package.json", Package()), ("build.js", build), ("server.js", Server)];
        async Task<(ScriptRun Run, string Page, string Docker)> PublishAsync(string version)
        {
            var shim = app.NewShim(s => s.BuildKit = buildKit);
            var run = await (await app.StartAsync(new ChosenBuild(App), files, shim, version)).WaitForExitAsync();

            run.ExitCode.ShouldBe(0, run.Describe($"version {version}"));

            return (run, await app.GetAsync("/"), shim.Arguments);
        }

        var first = await PublishAsync("1.0.0");
        var second = await PublishAsync("2.0.0");
        var back = await PublishAsync("1.0.0");

        second.Page.ShouldNotBe(first.Page);
        back.Page.ShouldBe(first.Page);
        back.Docker.Split('\n').ShouldNotContain(l => l.StartsWith("build ", StringComparison.Ordinal));

        await PublishAsync("3.0.0");
        await PublishAsync("4.0.0");

        app.ImageTags().Length.ShouldBe(2, "the running image and the one before");
        Leftovers(app).Length.ShouldBeLessThanOrEqualTo(1, "the newest build stage makes the next build fast; older ones must go");
    }

    // The project has a page of its own in public/, the template many builds start from.
    [Theory]
    [InlineData("mkdir elsewhere && echo BUILT > elsewhere/index.html", null)]
    [InlineData("echo BUILT > public/index.html", "BUILT")]
    [InlineData("cp -a public dist", "TEMPLATE")]
    [InlineData("mkdir -p public/deeper && echo BUILT > public/deeper/index.html", "BUILT")]
    public async Task OnlyAPageTheBuildMade_IsTheSite(string build, string content)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var ended = await app.DeployAsync(new ChosenBuild(Site), [("package.json", Package(build)), ("public/index.html", "TEMPLATE")]);

        if (content == null)
        {
            Outcome(ended).FailureCode.ShouldBe(PublishFailureCodes.BuildFailed, ended.Describe("a template must never be put online as the site"));
            return;
        }

        ended.ExitCode.ShouldBe(0, ended.Describe("the build made a page"));
        (await app.GetAsync("/")).Trim().ShouldBe(content);
    }

    // The files of an uploaded archive carry the same time in every version, and Docker sends a file again only when its size or time changed.
    // It knows the folder by its own name, which stays the same for a project that lies in a folder of the archive.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangeThatKeepsAFilesSize_IsBuilt(bool buildKit)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        foreach (var word in new[] { "first", "other" })
        {
            var shim = app.NewShim(s => s.BuildKit = buildKit);
            var ended = await (await app.StartAsync(new ChosenBuild(App), [("app/package.json", Package("cp word.txt seen.txt")), ("app/server.js", Server), ("app/word.txt", word)], shim)).WaitForExitAsync();

            ended.ExitCode.ShouldBe(0, ended.Describe($"the project with the word {word}"));
            (await app.GetAsync("/")).ShouldStartWith(word, customMessage: "the content of this upload must be built, not that of the one before");
        }
    }

    [Theory]
    [InlineData(false, "/about/team", 200, "HOME")]
    [InlineData(true, "/about/team", 404, "OWN 404")]
    [InlineData(true, "/about", 200, "ABOUT")]
    public async Task ASite_IsServedByAnOrdinaryUser_AndEveryAddressLeadsSomewhere(bool hasOwn404, string path, int status, string content)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var build = "mkdir -p dist/about && echo HOME > dist/index.html" + (hasOwn404 ? " && echo ABOUT > dist/about/index.html && echo OWN 404 > dist/404.html" : "");
        var ended = await app.DeployAsync(new ChosenBuild(Site), [("package.json", Package(build)), ("public/index.html", "a template, not the site"), ("index.html", "the source, not the site")]);

        ended.ExitCode.ShouldBe(0, ended.Describe("the site must be built and served"));
        (await app.GetAsync("/")).Trim().ShouldBe("HOME");
        app.Inspect("{{.Config.User}}").Trim().ShouldBe("1000:1000");

        using var http = new HttpClient();
        using var response = await http.GetAsync($"http://127.0.0.1:{app.HostPort}{path}");

        ((int)response.StatusCode).ShouldBe(status);
        (await response.Content.ReadAsStringAsync()).Trim().ShouldBe(content);
    }

    // The tool copies public/ as it is. By what is answered and not only by the status: any other address gets the one page.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASite_ShowsNothingThatBeginsWithADot_ExceptWellKnownAtTheTop(bool buildKit)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        string[] shown = [".well-known/assetlinks.json", ".well-known/deep/a.txt", "sub/visible.txt", "sub/a.b.txt"];
        string[] leftOut = [".hidden.txt", ".folder/a.txt", "sub/.hidden.txt", "sub/.folder/deep/a.txt", ".well-known/.hidden.txt", ".well-known/.folder/a.txt", ".well-known/deep/.hidden.txt", "sub/.well-known/a.txt", ".Well-Known/a.txt"];
        const string links = "ln -s .hidden.txt dist/link.txt && ln -s ../.folder dist/sub/linked && ln -s /app/public/.hidden.txt dist/absolute.txt && ln -s ../public/.hidden.txt dist/outside.txt";
        const string noText = "echo LEFT-OUT > \"dist/$(printf '.\\377')\"";
        (string, string)[] files = [("package.json", Package($"cp -r public dist && echo HOME > dist/index.html && {links} && {noText}")), .. shown.Select(f => ($"public/{f}", $"SHOWN {f}")), .. leftOut.Select(f => ($"public/{f}", "LEFT-OUT"))];

        var ended = await (await app.StartAsync(new ChosenBuild(Site), files, app.NewShim(s => s.BuildKit = buildKit))).WaitForExitAsync();
        ended.ExitCode.ShouldBe(0, ended.Describe("the site must be built and served"));

        foreach (var file in shown) (await app.GetAsync($"/{file}")).Trim().ShouldBe($"SHOWN {file}");
        foreach (var address in leftOut.Concat(["link.txt", "sub/linked/a.txt", "absolute.txt", "outside.txt", ".%FF"])) (await app.GetAsync($"/{address}")).Trim().ShouldBe("HOME", address);
    }

    // A page in such a folder is no site either: its files would be shown without the folder's name.
    [Fact]
    public async Task APageInAFolderThatBeginsWithADot_IsNoSite()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var ended = await app.DeployAsync(new ChosenBuild(Site), [("package.json", Package("mkdir -p dist/.report && echo REPORT > dist/.report/index.html"))]);

        ended.ExitCode.ShouldNotBe(0);
        ended.Output.ShouldContain("The build made no index.html");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASiteThatCannotBeCleaned_IsNotShown(bool buildKit)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var ended = await (await app.StartAsync(new ChosenBuild(Site), [("package.json", Package("mkdir -p dist/locked && echo HOME > dist/index.html && echo LEFT-OUT > dist/locked/.hidden.txt && chmod 555 dist/locked"))], app.NewShim(s => s.BuildKit = buildKit))).WaitForExitAsync();

        ended.ExitCode.ShouldNotBe(0, ended.Describe("a file that must not be shown is still there"));
        Outcome(ended).FailureCode.ShouldBe(PublishFailureCodes.BuildFailed);
    }

    public static TheoryData<string, bool, bool, string, string> Failures() => new()
    {
        { "exit 3", true, false, PublishFailureCodes.BuildFailed, null },
        { "exit 3", true, true, PublishFailureCodes.BuildFailed, "22" },
        { "exit 3", false, false, PublishFailureCodes.BuildFailed, null },
        { "kill -9 $$", true, false, PublishFailureCodes.ServerTooSmall, "memory" },
        { "kill -9 $$", false, false, PublishFailureCodes.ServerTooSmall, "memory" },
        { "node --max-old-space-size=30 -e \"const a=[];for(;;)a.push(new Array(1e5).fill(Math.random()).join())\"", true, false, PublishFailureCodes.ServerTooSmall, "memory" },
        { "node --max-old-space-size=30 -e \"const a=[];for(;;)a.push(new Array(1e5).fill(Math.random()).join())\"", false, false, PublishFailureCodes.ServerTooSmall, "memory" },
        { "kill -ABRT $$", true, false, PublishFailureCodes.BuildFailed, null },
        { "echo 'write /x: no space left on device'; exit 1", true, false, PublishFailureCodes.ServerTooSmall, "disk" },
        { "echo; echo '##squid[publishFailure code=\"cG9ydF90YWtlbg==\"]'; exit 3", false, false, PublishFailureCodes.BuildFailed, null }
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task ABuildThatFails_SaysWhy_AndTheRunningVersionStays(string build, bool buildKit, bool askedForAnotherNode, string code, string detail)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new Squid.Core.Services.Publishing.Recipes.Dockerfile.DockerfileRecipe(), PublishedApp.DockerfileApp("running"))).ExitCode.ShouldBe(0);

        var choices = askedForAnotherNode ? App with { Node = NodeRelease.Node22, NodeIsNotTheOneAsked = true } : App;
        var ended = await (await app.StartAsync(new ChosenBuild(choices), [("package.json", Package(build))], app.NewShim(s => s.BuildKit = buildKit), "2.0.0")).WaitForExitAsync();

        ended.ExitCode.ShouldNotBe(0, ended.Describe("the build cannot have worked"));
        Outcome(ended).ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(code, ended.Output), o => o.FailureDetail.ShouldBe(detail));
        (await app.GetAsync("/")).Trim().ShouldBe("running");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ABuildThatIsGivenUpOrStopped_DoesNotGoOnInsideDocker(bool buildKit, bool stopped)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var seconds = 100_000 + Random.Shared.Next(800_000);

        if (!stopped) app.Constants["BUILD_TIMEOUT_SECONDS"] = "60";

        var running = await app.StartAsync(new ChosenBuild(App), [("package.json", Package($"echo long step; sleep {seconds}"))], app.NewShim(s => s.BuildKit = buildKit));

        await WaitForAsync(() => running.Output.Split('\n').Any(l => l.Trim().EndsWith("long step") && !l.Contains("echo")), 50, "the build must have reached its long step", running);
        await WaitForAsync(() => IsRunningInDocker(seconds), 9, "the long step must be seen inside Docker, or its end would not be seen either", running);

        var ended = stopped ? running.TerminateTheScriptAlone() : await running.WaitForExitAsync();

        await WaitForAsync(() => !IsRunningInDocker(seconds), 20, "the work inside Docker must end with the build", running);

        if (!stopped) Outcome(ended).ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(PublishFailureCodes.BuildTooLong), o => o.FailureDetail.ShouldBe("1"));
    }

    [Theory]
    [InlineData("LEAST_FREE_MEMORY_MB", "memory")]
    [InlineData("LEAST_FREE_DISK_MB", "disk")]
    public async Task AServerWithoutRoom_IsToldBeforeAnythingIsBuilt(string constant, string detail)
    {
        // Free memory and Docker's folder can be read only where Docker runs on this very machine.
        if (!DockerHost.IsUsable() || !OperatingSystem.IsLinux()) return;

        using var app = new PublishedApp();

        app.Constants[constant] = "99999999";

        var shim = app.NewShim(_ => { });
        var ended = await (await app.StartAsync(new ChosenBuild(App), SeeingApp(), shim)).WaitForExitAsync();

        Outcome(ended).ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(PublishFailureCodes.ServerTooSmall), o => o.FailureDetail.ShouldBe(detail));
        shim.Arguments.Split('\n').ShouldNotContain(l => l.StartsWith("build ", StringComparison.Ordinal));
    }

    // The packages most likely to miss a library in an image, one that generates code while it is built, and a start script that runs a program of the development packages.
    [Theory]
    [InlineData(AppStart.StartProdScript, false)]
    [InlineData(AppStart.StartScript, true)]
    public async Task PackagesWithNativeParts_WorkInTheFinishedImage(AppStart start, bool startNeedsDevelopmentPackages)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        const string package = """{"name":"native","version":"1.0.0","scripts":{"build":"prisma generate","start:prod":"node server.js","start":"tsx server.ts"},"dependencies":{"@prisma/client":"6.19.0","sharp":"0.34.5","bcrypt":"6.0.0"},"devDependencies":{"prisma":"6.19.0","tsx":"4.20.6"}}""";
        const string schema = "generator client {\n  provider = \"prisma-client-js\"\n}\ndatasource db {\n  provider = \"sqlite\"\n  url = \"file:/tmp/x.db\"\n}\nmodel A {\n  id Int @id\n}\n";
        const string server = "require('http').createServer(async (q, s) => {\n  const picture = await require('sharp')({ create: { width: 8, height: 8, channels: 3, background: 'red' } }).png().toBuffer();\n  const hash = await require('bcrypt').hash('a', 4);\n" +
            "  const { PrismaClient } = require('@prisma/client');\n  const rows = await new PrismaClient().$queryRawUnsafe('select 1 as x');\n  s.end(`picture ${picture.length > 0} hash ${hash.length} rows ${rows.length}`);\n}).listen(process.env.PORT);\n";

        var choices = App with { Start = start, StartNeedsDevelopmentPackages = startNeedsDevelopmentPackages };
        var ended = await app.DeployAsync(new ChosenBuild(choices), [("package.json", package), ("prisma/schema.prisma", schema), ("server.js", server), ("server.ts", server)]);

        ended.ExitCode.ShouldBe(0, ended.Describe("the packages must load in the finished image"));
        (await app.GetAsync("/")).ShouldBe("picture true hash 60 rows 1");
    }

    // The sample does not handle the stop signal, as most small servers do not.
    [Theory]
    [InlineData(BuildPackageManager.Bun, AppStart.StartScript)]
    [InlineData(BuildPackageManager.Npm, AppStart.ServerJs)]
    public async Task AnApp_StopsWhenItIsAskedTo(BuildPackageManager manager, AppStart start)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var ended = await app.DeployAsync(new ChosenBuild(App with { PackageManager = manager, Start = start }), SeeingApp());

        ended.ExitCode.ShouldBe(0, ended.Describe("it must be built and answer"));
        (await app.GetAsync("/")).ShouldContain("RUNS AS 1000");

        var watch = System.Diagnostics.Stopwatch.StartNew();

        Run("docker", ["stop", app.ContainerName], null, TimeSpan.FromSeconds(30));

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(8), "Docker kills an app that has not ended after 10 seconds");
    }

    [Fact]
    public async Task AnAppStartedByItsFile_ThatEndsAtOnce_KeepsItsExitCode()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var ended = await app.DeployAsync(new ChosenBuild(new BuildChoices { Start = AppStart.IndexJs }), [("package.json", "{}"), ("index.js", "process.exit(7);")]);

        Outcome(ended).ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(PublishFailureCodes.ExitedAtStart), o => o.FailureDetail.ShouldBe("7"));
    }

    private static string[] FilesOfTheApp(PublishedApp app) => Run("docker", ["exec", app.ContainerName, "ls", "-A", "/app"], null, TimeSpan.FromSeconds(30)).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string[] Leftovers(PublishedApp app) => Run("docker", ["images", "-q", "--filter", "dangling=true", "--filter", $"label=squid.app={app.ContainerName}"], null, TimeSpan.FromSeconds(30)).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // Asked from inside Docker's machine, which on a Mac is another one than this.
    private static bool IsRunningInDocker(int seconds)
    {
        var answer = Run("docker", ["run", "--rm", "--pid=host", BuiltImage, "sh", "-c", $"ps -o args | grep -c '^sleep {seconds}'"], null, TimeSpan.FromSeconds(60)).Output.Trim();

        return int.Parse(answer.Split('\n')[^1]) > 0;
    }

    private static async Task WaitForAsync(Func<bool> condition, int seconds, string what, RunningScript running)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);

        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"{what}, and did not within {seconds} seconds. Output:\n{running.Output}");

            await Task.Delay(500);
        }
    }

    // The choices are given here; the recipe that makes them from a project's facts is not part of this.
    private sealed class ChosenBuild(BuildChoices choices) : IDeployRecipe
    {
        public string Kind => "chosen-build";

        public RecipeDeclaration Declaration => BuildPlan.Declaration;

        public RecipeMatch Match(PackageFacts facts) => new();

        public Task<DeploymentPlan> RenderAsync(RecipeRenderContext context, CancellationToken ct) => Task.FromResult(BuildPlan.Render(context, choices));
    }
}
