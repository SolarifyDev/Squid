using Shouldly;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Models.Publishing;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>An app of several parts: how they come online, change and go. Fidelity tier: HIGH, see <see cref="PublishRecipeDockerTest"/>.</summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public class PublishRecipePartsDockerE2ETests : PublishRecipePartsDockerTest
{
    [Fact]
    public async Task TheParts_ComeOnline_FindEachOtherByName_AndOnlyThePublicOneHasAPort()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "api", "worker");

        await DeployedAsync(app, "1.0.0");

        (await app.GetAsync("/")).ShouldBe("1.0.0");
        ShouldBeOnline(app, "1.0.0", "api", "worker");
        Fetch(app.PartContainer("worker"), "http://web:8080/").ShouldBe("1.0.0");
        Fetch(app.PartContainer("worker"), "http://api:8080/").ShouldBe("1.0.0");
        Docker("port", app.PartContainer("api")).Output.Trim().ShouldBeEmpty();
        Docker("run", "--rm", BuiltImage, "wget", "-qO-", "-T", "3", $"http://{AddressOf(app.PartContainer("api"))}:8080/").ExitCode.ShouldNotBe(0, "a container of another app does not reach an internal part");
    }

    [Fact]
    public async Task EveryPart_GetsTheAppsVariablesAndItsOwn_AndNothingOfAnother()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "api", "worker");
        app.Variables = new() { ["SHARED"] = "of the app", ["LEVEL"] = "app", ["TEXT"] = "two\nlines" };
        app.PartVariables = new() { [("API", "API_KEY")] = "only-api", [("worker", "level")] = "worker", [("worker", "WORKER_KEY")] = "a'b\"c $(id) `id`" };

        await DeployedAsync(app, "1.0.0");

        EnvironmentOf(app.ContainerName).ShouldBe(["LEVEL=app", "SHARED=of the app", "TEXT=two\nlines"]);
        EnvironmentOf(app.PartContainer("api")).ShouldBe(["API_KEY=only-api", "LEVEL=app", "SHARED=of the app", "TEXT=two\nlines"]);
        EnvironmentOf(app.PartContainer("worker")).ShouldBe(["SHARED=of the app", "TEXT=two\nlines", "WORKER_KEY=a'b\"c $(id) `id`", "level=worker"]);
        app.FilesHolding("only-api").ShouldBeEmpty();

        string[] EnvironmentOf(string container) => System.Text.Json.JsonSerializer.Deserialize<string[]>(Docker("inspect", "--format", "{{json .Config.Env}}", container).Output).Where(v => !v.StartsWith("PATH=")).Order(StringComparer.Ordinal).ToArray();
    }

    [Theory]
    [InlineData(null, null, null, "PORT=8080")]
    [InlineData("web", "1234", null, "PORT=1234")]
    [InlineData("worker", "1234", null, "PORT=8080")]
    [InlineData(null, null, "web", "PORT=3000")]
    [InlineData(null, null, "worker", "PORT=8080")]
    public async Task OnlyThePublicPart_IsToldItsPort_UnlessItsImageSetsOne(string partWithItsOwn, string value, string imageWithItsOwn, string ofThePublicPart)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "worker");

        if (partWithItsOwn != null) app.PartVariables = new() { [(partWithItsOwn, "PORT")] = value };

        var files = FilesOf(app, "1.0.0").Select(f => f.Path == $"app/{imageWithItsOwn}/Dockerfile" ? (f.Path, f.Content + "ENV PORT=3000\n") : f);

        await DeployedAsync(app, "1.0.0", [.. files, ("app/.env.example", "PORT=3000\n")]);

        PortOf(app.ContainerName).ShouldBe([ofThePublicPart]);
        PortOf(app.PartContainer("worker")).ShouldBe(partWithItsOwn == "worker" ? [$"PORT={value}"] : imageWithItsOwn == "worker" ? ["PORT=3000"] : []);

        string[] PortOf(string container) => System.Text.Json.JsonSerializer.Deserialize<string[]>(Docker("inspect", "--format", "{{json .Config.Env}}", container).Output).Where(v => v.StartsWith("PORT=")).ToArray();
    }

    // Squid publishes again with the port that is named. It has to be the public part's, whatever the others listen on.
    [Fact]
    public async Task APublicPartOnAnotherPort_SaysItsOwnPort_AndTheOneItWasAskedOn()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "worker");
        var files = FilesOf(app, "1.0.0").Select(f => f.Path == "app/web/Dockerfile" ? (f.Path, f.Content.Replace("8080", "3000")) : f).ToArray();
        files.ShouldContain(f => f.Item1 == "app/web/Dockerfile" && f.Item2.Contains("3000"));

        var failed = await DeployAsync(app, "1.0.0", files);

        failed.ExitCode.ShouldNotBe(0);
        Outcome(failed).ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(PublishFailureCodes.PortMismatch), o => (o.FailureDetail, o.IsOnlyPort, o.AskedPort).ShouldBe(("3000", true, 8080)));
    }

    [Fact]
    public async Task ANewVersion_ReplacesEveryPart_AddsNewOnes_AndTakesOldOnesAway()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "api", "worker");

        await DeployedAsync(app, "1.0.0");
        await DeployedAsync(app, "2.0.0");

        ShouldBeOnline(app, "2.0.0", "api", "worker");

        app.Parts = Parts("web", "api", "mailer");
        await DeployedAsync(app, "3.0.0");

        ShouldBeOnline(app, "3.0.0", "api", "mailer");
        Docker("images", "-q", $"{app.ContainerName}.worker").Output.Trim().ShouldBeEmpty("the images of a part that is gone go too");
    }

    [Fact]
    public async Task AnEmptyList_LeavesOnlyThePublicContainer_AndNoNetwork()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "api", "worker");

        await DeployedAsync(app, "1.0.0");
        var port = app.HostPort;
        app.Parts = [];
        await DeployedAsync(app, "2.0.0", [.. FilesOf("2.0.0", "api", "worker"), ("app/Dockerfile", WebDockerfile + "EXPOSE 8080\n"), ("app/www/index.html", "2.0.0")]);

        app.ContainersOf().ShouldBe([app.ContainerName]);
        (await PublishedApp.GetAsync(port, "/")).ShouldBe("2.0.0");
        Docker("network", "inspect", app.ContainerName).ExitCode.ShouldNotBe(0, "the network is gone");
        app.Inspect("{{json .NetworkSettings.Networks}}").ShouldContain("\"bridge\"");
    }

    [Fact]
    public async Task AnAppOfOnePart_BecomesOneOfSeveral_KeepingItsPort_AndAFailureLeavesItAsItWas()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        app.Parts = null;

        await DeployedAsync(app, "1.0.0", PublishedApp.DockerfileApp("1.0.0"));
        var before = app.StartedAt();

        app.Parts = Parts("web", "worker");
        var failed = await DeployAsync(app, "2.0.0", [.. FilesOf("2.0.0", "worker"), ("app/web/Dockerfile", $"FROM {BuiltImage}\nCMD [\"sh\",\"-c\",\"exit 3\"]\n")]);

        failed.ExitCode.ShouldNotBe(0);
        failed.Output.ShouldContain("on a Docker network of their own", Case.Sensitive, failed.Describe("a check that fails says what is different now"));
        app.StartedAt().ShouldBe(before, "the version online was not touched");
        app.ContainersOf().ShouldBe([app.ContainerName]);
        Docker("network", "inspect", app.ContainerName).ExitCode.ShouldNotBe(0);

        await DeployedAsync(app, "3.0.0");
        ShouldBeOnline(app, "3.0.0", "worker");
    }

    [Fact]
    public async Task WhileTheNewPublicPartIsChecked_TheOthersStillReachTheOldOne()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "worker");

        await DeployedAsync(app, "1.0.0");
        var running = await StartAsync(app, "2.0.0", s => s.PauseAfter = "run");

        await running.WaitUntilPausedAsync();

        app.IsRunning(app.ContainerName + "-candidate").ShouldBeTrue();
        for (var i = 0; i < 5; i++) Fetch(app.PartContainer("worker"), "http://web:8080/").ShouldBe("1.0.0");

        running.Terminate();
        ShouldBeOnline(app, "1.0.0", "worker");
    }

    [Fact]
    public async Task PartsOfTheSameDockerfile_ShareOneImage_AndEachRunsItsStageAndCommand()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        const string dockerfile = $"FROM {BuiltImage} AS jobs\nCMD [\"sleep\",\"999\"]\nFROM {BuiltImage}\nCOPY www /www\nCMD [\"httpd\",\"-f\",\"-p\",\"8080\",\"-h\",\"/www\"]\n";
        app.Parts = [new() { Name = "web", Public = true, Port = 8080 }, new() { Name = "clock", Command = "sleep 777" }, new() { Name = "jobs", Stage = "jobs" }];

        var run = await DeployedAsync(app, "1.0.0", [("app/Dockerfile", dockerfile), ("app/www/index.html", "1.0.0")]);

        ImageOf(app.PartContainer("clock")).ShouldBe(ImageOf(app.ContainerName));
        run.Output.Split("Building image").Length.ShouldBe(3, run.Describe("two images for three parts"));
        Docker("inspect", "--format", "{{json .Config.Cmd}}", app.PartContainer("clock")).Output.Trim().ShouldBe("[\"sleep\",\"777\"]");
        Docker("inspect", "--format", "{{json .Config.Cmd}}", app.PartContainer("jobs")).Output.Trim().ShouldBe("[\"sleep\",\"999\"]");
    }

    // Nothing here may run on the server, and the program gets it as it was written.
    [Fact]
    public async Task ACommand_ArrivesAsItWasWritten()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        app.Parts = [new() { Name = "web", Public = true, Port = 8080 }, new() { Name = "worker", Command = "sh /show.sh --name \"two  words\" 'it''s' -x `id` #{Squid.Project.Id} * ~ \"\" \\\"" }, new() { Name = "shell", Command = "echo \"$HOME;x\" > /out && exec sh /show.sh" }];

        await DeployedAsync(app, "1.0.0", [("app/Dockerfile", $"FROM {BuiltImage}\nCOPY . /\nCMD [\"httpd\",\"-f\",\"-p\",\"8080\",\"-h\",\"/www\"]\n"), ("app/www/index.html", "1.0.0"), ("app/show.sh", "for a in \"$@\"; do echo \"[$a]\"; done\nwhile :; do sleep 1; done\n")]);

        Docker("logs", app.PartContainer("worker")).Output.Trim().Split('\n').ShouldBe(["[--name]", "[two  words]", "[its]", "[-x]", "[`id`]", "[#{Squid.Project.Id}]", "[*]", "[~]", "[]", "[\"]"]);
        Docker("exec", app.PartContainer("shell"), "cat", "/out").Output.Trim().ShouldBe("/root;x");
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("dockerfile")]
    public async Task ALinkThatLeadsOutOfThePackage_IsRefused_BeforeAnythingIsBuilt(string what)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "worker");
        app.Parts[1].Folder = "link";
        app.Parts[1].Dockerfile = "worker/Dockerfile";
        app.AfterExtraction = folder => Directory.CreateSymbolicLink(Path.Combine(folder, "app", "link"), app.Root);

        if (what == "dockerfile")
        {
            app.Parts[1].Folder = null;
            app.Parts[1].Dockerfile = "link/secret.txt";
            File.WriteAllText(Path.Combine(app.Root, "secret.txt"), $"FROM {BuiltImage}\n");
        }

        var run = await DeployAsync(app, "1.0.0");

        run.ExitCode.ShouldNotBe(0);
        run.Output.ShouldContain("of the part 'worker' is not in this version of the project", Case.Sensitive, run.Describe("it names the part"));
        run.Output.ShouldNotContain("Building image");
        app.ContainersOf().ShouldBeEmpty();
    }

    [Fact]
    public async Task SomebodyElsesContainersAndNetworks_AreNeverTouched()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "worker");
        var similar = app.ContainerName + "xworker";
        var taken = app.PartContainer("worker");

        try
        {
            Docker("run", "-d", "--name", similar, "--label", $"squid.app={app.ContainerName}", "--label", "squid.part=worker", BuiltImage, "sleep", "999").ExitCode.ShouldBe(0);
            Docker("run", "-d", "--name", taken, BuiltImage, "sleep", "999").ExitCode.ShouldBe(0);

            var refused = await DeployAsync(app, "1.0.0");

            refused.ExitCode.ShouldNotBe(0);
            refused.Output.ShouldContain($"a container named '{taken}' on this server that Squid did not make");
            app.IsRunning(taken).ShouldBeTrue();

            Docker("rm", "-f", taken);
            Docker("network", "create", app.ContainerName).ExitCode.ShouldBe(0);
            (await DeployAsync(app, "1.0.0")).Output.ShouldContain($"a Docker network named '{app.ContainerName}' on this server that Squid did not make");
            Docker("network", "inspect", app.ContainerName).ExitCode.ShouldBe(0, "it is still there");

            Docker("network", "rm", app.ContainerName);
            await DeployedAsync(app, "1.0.0");
            await DeployedAsync(app, "2.0.0");
            app.IsRunning(similar).ShouldBeTrue("its label alone does not make it this app's");
        }
        finally
        {
            Docker("rm", "-f", similar);
        }
    }

    [Fact]
    public async Task TwoApps_WithTheSamePartNames_DoNotMeet()
    {
        if (!DockerHost.IsUsable()) return;

        using var one = NewApp("web", "worker");
        using var two = NewApp("web", "worker");

        await DeployedAsync(one, "1.0.0");
        await DeployedAsync(two, "2.0.0");

        Fetch(one.PartContainer("worker"), "http://web:8080/").ShouldBe("1.0.0");
        Fetch(two.PartContainer("worker"), "http://web:8080/").ShouldBe("2.0.0");

        await DeployedAsync(two, "3.0.0");
        ShouldBeOnline(one, "1.0.0", "worker");
    }
}
