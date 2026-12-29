using System.Linq;
using Shouldly;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Publishing;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>The files an app keeps from version to version, whatever happens in between. Fidelity tier: HIGH, see <see cref="PublishRecipeDockerTest"/>.</summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public class PublishRecipeKeepFilesDockerE2ETests : PublishRecipeDockerTest
{
    private const string Folder = "/data";

    // Writes a line each time it starts, so what a check of the new version wrote would show.
    private const string CountsItsStarts = "[\"sh\",\"-c\",\"echo started >> /data/starts; exec httpd -f -p 8080 -h /www\"]";

    private static PublishedApp NewApp(string keeps = Folder) => new() { KeepFolder = keeps };

    private static (string Path, string Content)[] App(string content, string lines = "RUN mkdir -p /data", string command = "[\"httpd\",\"-f\",\"-p\",\"8080\",\"-h\",\"/www\"]") => [("app/Dockerfile", $"FROM {BuiltImage}\nCOPY www /www\n{lines}\nEXPOSE 8080\nCMD {command}\n"), ("app/www/index.html", content)];

    private static ScriptRun Docker(params string[] arguments) => Run("docker", arguments, null, TimeSpan.FromSeconds(60));

    private static string In(PublishedApp app, string command)
    {
        var run = Docker("exec", "--user", "0", app.ContainerName, "sh", "-c", command);

        run.ExitCode.ShouldBe(0, run.Describe($"'{command}' in the app"));

        return run.Output.Trim();
    }

    private static string Volume(PublishedApp app, int number) => $"{app.ContainerName}-files-{number}";

    private static async Task DeployedAsync(PublishedApp app, string version, (string Path, string Content)[] files = null)
    {
        var run = await app.DeployAsync(new DockerfileRecipe(), files ?? App(version), version);

        run.ExitCode.ShouldBe(0, run.Describe($"version {version} must come online"));
        (await app.GetAsync("/")).ShouldBe(version);
    }

    private static async Task<ScriptRun> RefusedAsync(PublishedApp app, string code, string detail, (string Path, string Content)[] files = null)
    {
        var run = await app.DeployAsync(new DockerfileRecipe(), files ?? App("refused"), "9.9.9");

        run.ExitCode.ShouldNotBe(0, run.Describe("it must be refused"));
        Outcome(run).ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(code, run.Describe("the reason")), o => o.FailureDetail.ShouldBe(detail));

        return run;
    }

    [Fact]
    public async Task TheFiles_AreThereInTheNextVersion_WithTheirOwnersAndRights_AndOnlyThoseOfTheFolder()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        var withOneOfItsOwn = "RUN mkdir -p /data && echo image > /data/from-image";

        await DeployedAsync(app, "1.0.0", App("1.0.0", withOneOfItsOwn));
        In(app, "cat /data/from-image").ShouldBe("image", "the first files are those of the project");
        In(app, "rm /data/from-image; mkdir -p '/data/a b/c'; echo mine > '/data/a b/c/f'; chown -R 1234:2345 '/data/a b'; chmod 640 '/data/a b/c/f'; ln -s c '/data/a b/link'; echo gone > /elsewhere");

        await DeployedAsync(app, "2.0.0", App("2.0.0", withOneOfItsOwn));

        In(app, "cat '/data/a b/link/f'; stat -c '%u:%g %a' '/data/a b/c/f'; ls /data").ShouldBe("mine\n1234:2345 640\na b", "a file that was deleted does not come back from the image");
        In(app, "test ! -e /elsewhere");
    }

    [Fact]
    public async Task EveryVersion_HasAVolumeOfItsOwn_AndOnlyTheOneBeforeStays()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0");
        app.Volumes().ShouldBe([Volume(app, 1)]);

        await DeployedAsync(app, "2.0.0");
        app.Volumes().ShouldBe([Volume(app, 1), Volume(app, 2)]);

        await DeployedAsync(app, "3.0.0");
        app.Volumes().ShouldBe([Volume(app, 2), Volume(app, 3)]);

        app.Inspect("{{range .Mounts}}{{.Type}} {{.Name}} {{.Destination}}{{end}}").Trim().ShouldBe($"volume {Volume(app, 3)} {Folder}");
        Docker("volume", "inspect", "--format", "{{index .Labels \"squid.files\"}} {{index .Labels \"squid.project\"}} {{index .Labels \"squid.environment\"}}", Volume(app, 3)).Output.Trim().ShouldBe($"{Folder} {app.ProjectId} {app.EnvironmentId}");
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    [Fact]
    public async Task TheCheckOfANewVersion_NeverSeesTheRealFiles()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0", App("1.0.0", command: CountsItsStarts));
        In(app, "cat /data/starts").ShouldBe("started");

        await DeployedAsync(app, "2.0.0", App("2.0.0", command: CountsItsStarts));
        In(app, "cat /data/starts").ShouldBe("started\nstarted");
    }

    [Fact]
    public async Task ANewVersionThatDoesNotStayOnline_GoesBack_ToTheFilesOfTheOneBefore()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0");
        In(app, "echo mine > /data/f");

        var running = await app.StartAsync(new DockerfileRecipe(), App("2.0.0"), app.NewShim(s => s.StopAfterRun = 2), "2.0.0");
        var ended = await running.WaitForExitAsync();

        ended.ExitCode.ShouldNotBe(0);
        ended.Output.ShouldContain("has its own files again");
        ShouldBeAsBefore(app, await PublishedApp.GetFromRestoredAsync(app.HostPort, "/"));
    }

    private static void ShouldBeAsBefore(PublishedApp app, string online)
    {
        online.ShouldBe("1.0.0");
        In(app, "cat /data/f").ShouldBe("mine");
        app.Volumes().ShouldBe([Volume(app, 1)], "a copy that never came online does not stay");
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    // After the running version was stopped, after it was renamed, with the container for the copy made, in the copy, and with the new version started.
    [Theory]
    [InlineData("stop", 1)]
    [InlineData("rename", 1)]
    [InlineData("create", 2)]
    [InlineData("cp", 5)]
    [InlineData("run", 2)]
    public async Task StoppedAnywhere_ItGoesBack_ToTheFilesOfTheVersionBefore(string after, int nth)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0");
        In(app, "echo mine > /data/f");

        var running = await app.StartAsync(new DockerfileRecipe(), App("2.0.0"), app.NewShim(s => (s.PauseAfter, s.PauseNth) = (after, nth)), "2.0.0");

        await running.WaitUntilPausedAsync();
        app.IsRunning(app.ContainerName).ShouldBe(after == "run");

        var ended = after == "cp" ? running.TerminateTheScriptAlone() : running.Terminate();

        ended.ExitCode.ShouldBe(143, ended.Describe("SIGTERM"));
        ShouldBeAsBefore(app, await PublishedApp.GetFromRestoredAsync(app.HostPort, "/"));
    }

    [Theory]
    [InlineData("stop", 1)]
    [InlineData("rename", 1)]
    [InlineData("create", 2)]
    [InlineData("run", 2)]
    public async Task KilledAnywhere_TheNextVersionHasTheFiles_AndNothingIsLeftOver(string after, int nth)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0");
        In(app, "echo mine > /data/f");

        var running = await app.StartAsync(new DockerfileRecipe(), App("2.0.0"), app.NewShim(s => (s.PauseAfter, s.PauseNth) = (after, nth)), "2.0.0");

        await running.WaitUntilPausedAsync();
        running.Kill();

        await DeployedAsync(app, "3.0.0");

        In(app, "cat /data/f").ShouldBe("mine");
        app.Volumes().Length.ShouldBe(2, "this version's and the one's before");
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    // The script is killed when the new version runs, so the one before is still there. People use the new one until it hangs, and somebody publishes again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AVersionWhoseDeploymentWasInterrupted_AndThatWasUsed_LosesNoFile(bool nextOneWorks)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0");
        In(app, "echo mine > /data/f");

        var running = await app.StartAsync(new DockerfileRecipe(), App("2.0.0"), app.NewShim(s => (s.PauseAfter, s.PauseNth) = ("run", 2)), "2.0.0");
        await running.WaitUntilPausedAsync();
        running.Kill();
        In(app, "echo later > /data/later");
        Docker("kill", "--signal", "STOP", app.ContainerName);

        if (nextOneWorks)
        {
            await DeployedAsync(app, "3.0.0");

            In(app, "cat /data/f /data/later").ShouldBe("mine\nlater");
            app.Volumes().ShouldBe([Volume(app, 2), Volume(app, 3)], "the one before is that of the version that was used");
        }
        else
        {
            var run = await app.DeployAsync(new DockerfileRecipe(), App("3.0.0", command: "[\"false\"]"), "3.0.0");
            run.ExitCode.ShouldNotBe(0, run.Describe("it does not start"));

            Docker("kill", "--signal", "CONT", app.ContainerName);
            In(app, "cat /data/f /data/later").ShouldBe("mine\nlater");
        }

        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    // A copy of the version that is online, from a run that was killed or an older Squid: whether a version was ever used with it, nobody can say.
    [Fact]
    public async Task AVolumeNobodyCanVouchFor_Stays_AndIsNamed()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0");
        var live = app.Inspect("{{.Id}}").Trim();
        var (copy, orphan) = (Volume(app, 2), Volume(app, 3));
        foreach (var (volume, from) in new[] { (copy, live), (orphan, "0123456789ab") }) Docker("volume", "create", "--label", $"squid.app={app.ContainerName}", "--label", $"squid.project={app.ProjectId}", "--label", $"squid.environment={app.EnvironmentId}", "--label", $"squid.files={Folder}", "--label", $"squid.files.from={from}", "--label", $"squid.files.before={Volume(app, 1)}", volume);

        var run = await app.DeployAsync(new DockerfileRecipe(), App("2.0.0"), "2.0.0");
        run.ExitCode.ShouldBe(0, run.Describe("they are in nobody's way"));
        run.Output.ShouldContain($"There are more files of '{Folder}', in {orphan}, {copy}.");
        app.Volumes().ShouldBe([Volume(app, 1), copy, orphan, Volume(app, 4)]);

        await DeployedAsync(app, "3.0.0");
        app.Volumes().ShouldBe([copy, orphan, Volume(app, 4), Volume(app, 5)], "what is older than the one before goes, and only that");
    }

    [Theory]
    [InlineData("squid.app")]
    [InlineData("squid.project")]
    [InlineData("squid.environment")]
    [InlineData("squid.files")]
    public async Task AVolumeWithOneLabelOfAnother_IsNeverRemoved(string label)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        var labels = new Dictionary<string, string> { ["squid.app"] = app.ContainerName, ["squid.project"] = $"{app.ProjectId}", ["squid.environment"] = $"{app.EnvironmentId}", ["squid.files"] = Folder };
        var check = $"{app.ContainerName}-files-check";
        labels[label] = label == "squid.files" ? "/other" : "0";

        try
        {
            Docker(["volume", "create", .. labels.SelectMany(l => new[] { "--label", $"{l.Key}={l.Value}" }), check]).ExitCode.ShouldBe(0);

            await app.DeployAsync(new DockerfileRecipe(), App("1.0.0"), "1.0.0");

            Docker("volume", "inspect", check).ExitCode.ShouldBe(label == "squid.files" ? 1 : 0, "the folder of the check is empty whatever its path was");
        }
        finally
        {
            Docker("volume", "rm", check);
        }
    }

    [Fact]
    public async Task AFolderTheAppMakesDuringTheBuild_IsTakenAlong()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp(null);
        await DeployedAsync(app, "1.0.0", App("1.0.0", lines: ""));

        app.KeepFolder = Folder;
        var running = await app.StartAsync(new DockerfileRecipe(), App("2.0.0", $"RUN mkdir -p /data && sleep 8 && echo {Guid.NewGuid():N}"), app.NewShim(_ => { }), "2.0.0");
        await UntilItBuildsAsync(running);
        In(app, "mkdir /data && echo first > /data/f");
        var ended = await running.WaitForExitAsync();

        ended.ExitCode.ShouldBe(0, ended.Describe("it comes online"));
        In(app, "cat /data/f").ShouldBe("first");
    }

    [Theory]
    [InlineData(false)]     // no folder when it was looked at, too large now
    [InlineData(true)]      // small then, far too large now
    public async Task FilesThatBecomeTooManyDuringTheBuild_LeaveTheVersionBeforeOnline(bool wasThere)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp(wasThere ? Folder : null);
        await DeployedAsync(app, "1.0.0", App("1.0.0", lines: ""));

        app.KeepFolder = Folder;
        app.Constants["KEEP_LIMIT_MB"] = "1";
        var running = await app.StartAsync(new DockerfileRecipe(), App("2.0.0", $"RUN mkdir -p /data && sleep 8 && echo {Guid.NewGuid():N}"), app.NewShim(_ => { }), "2.0.0");
        await UntilItBuildsAsync(running);
        In(app, "mkdir -p /data && head -c 5000000 /dev/zero > /data/f");
        var ended = await running.WaitForExitAsync();

        ended.ExitCode.ShouldNotBe(0, ended.Describe("it goes back"));
        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/")).ShouldBe("1.0.0");
        In(app, "wc -c < /data/f").ShouldBe("5000000");
        app.Volumes().Length.ShouldBe(wasThere ? 1 : 0);
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    private static async Task UntilItBuildsAsync(RunningScript running)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);

        while (!running.Output.Contains("Building image", StringComparison.Ordinal))
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"The script did not start to build. Output:\n{running.Output}");

            await Task.Delay(200);
        }

        await Task.Delay(1000);
    }

    [Fact]
    public async Task AnAppThatStartsToKeepAFolder_KeepsWhatIsAlreadyInIt()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        await DeployedAsync(app, "1.0.0");
        app.Volumes().ShouldBeEmpty();
        In(app, "echo mine > /data/f");

        app.KeepFolder = Folder;
        await DeployedAsync(app, "2.0.0");

        In(app, "cat /data/f").ShouldBe("mine");
        app.Volumes().ShouldBe([Volume(app, 1)]);
    }

    [Fact]
    public async Task AFolderTheVersionBeforeDidNotHave_StartsWithWhatTheNewOneHas()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        await DeployedAsync(app, "1.0.0", App("1.0.0", lines: ""));

        app.KeepFolder = Folder;
        await DeployedAsync(app, "2.0.0", App("2.0.0", "RUN mkdir -p /data && echo image > /data/from-image"));

        In(app, "cat /data/from-image").ShouldBe("image");
    }

    [Fact]
    public async Task AFolderNoImageHas_IsMade()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0", App("1.0.0", lines: ""));
        In(app, "echo mine > /data/f");
        await DeployedAsync(app, "2.0.0", App("2.0.0", lines: ""));

        In(app, "cat /data/f").ShouldBe("mine");
    }

    [Fact]
    public async Task AUserWhoOwnsTheFolder_CanWriteInIt_InEveryVersion()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        const string lines = "RUN mkdir -p /data && chown 1234:1234 /data && chmod 750 /data\nUSER 1234";

        await DeployedAsync(app, "1.0.0", App("1.0.0", lines, CountsItsStarts));
        await DeployedAsync(app, "2.0.0", App("2.0.0", lines, CountsItsStarts));

        In(app, "cat /data/starts").ShouldBe("started\nstarted");
        In(app, "stat -c '%u:%g %a' /data").ShouldBe("1234:1234 750");
        Docker("exec", app.ContainerName, "sh", "-c", "echo new > /data/new").ExitCode.ShouldBe(0, "as the app's own user");
    }

    [Fact]
    public async Task AFolderThatIsALink_IsKeptAsWell()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        const string lines = "RUN mkdir -p /srv/files && chown 1234:1234 /srv/files && ln -s /srv/files /data";

        await DeployedAsync(app, "1.0.0", App("1.0.0", lines));
        In(app, "echo mine > /data/f");
        await DeployedAsync(app, "2.0.0", App("2.0.0", lines));
        await DeployedAsync(app, "3.0.0", App("3.0.0"));

        In(app, "cat /data/f; stat -c '%u:%g' /data; ls /data").ShouldBe("mine\n1234:1234\nf");
    }

    [Fact]
    public async Task TheAppsVariables_StillReachIt()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        app.Variables = new() { ["KEY"] = "a'b\"c\nd" };

        await DeployedAsync(app, "1.0.0");
        await DeployedAsync(app, "2.0.0");

        app.EnvironmentOfTheApp()["KEY"].ShouldBe("a'b\"c\nd");
        app.Volumes().Length.ShouldBe(2);
    }

    [Theory]
    [InlineData("not_writable", "RUN mkdir -p /data\nUSER 1234")]
    [InlineData("volume_inside", "RUN mkdir -p /data\nVOLUME /data/db")]
    [InlineData("holds_program", "WORKDIR /data\nCOPY www /data")]
    [InlineData("holds_program", "WORKDIR /data/app\nCOPY www /data/app")]
    [InlineData("holds_program", "RUN mkdir -p /data && cp /bin/httpd /data/httpd\nENTRYPOINT [\"/data/httpd\"]")]
    public async Task AFolderThatCannotWork_IsRefused_WhileTheVersionBeforeStaysOnline(string problem, string lines)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0");
        var startedAt = app.StartedAt();

        await RefusedAsync(app, PublishFailureCodes.KeepFolderUnusable, problem, App("refused", lines));

        app.StartedAt().ShouldBe(startedAt, "it was never stopped");
        app.Volumes().ShouldBe([Volume(app, 1)]);
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    [Theory]
    [InlineData("KEEP_LIMIT_MB", "1", PublishFailureCodes.KeptFilesTooLarge, "1")]
    [InlineData("KEEP_SPARE_MB", "999999999", PublishFailureCodes.ServerTooSmall, PublishShortages.Disk)]
    public async Task FilesThatAreTooMany_AreFoundBeforeTheAppIsStopped(string constant, string value, string code, string detail)
    {
        if (!DockerHost.IsUsable()) return;
        if (code == PublishFailureCodes.ServerTooSmall && !OperatingSystem.IsLinux()) return;     // Docker's folder is in a machine of its own there, so its disk cannot be measured

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0");
        In(app, "head -c 2000000 /dev/zero > /data/f");
        var startedAt = app.StartedAt();

        app.Constants[constant] = value;
        await RefusedAsync(app, code, detail);

        app.StartedAt().ShouldBe(startedAt, "it was never stopped");
        app.Volumes().ShouldBe([Volume(app, 1)]);
    }

    [Fact]
    public async Task WithoutItsContainer_AnAppGoesOnWithTheOnlyFilesThereAre()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0");
        In(app, "echo mine > /data/f");
        Docker("rm", "-f", app.ContainerName);

        await DeployedAsync(app, "2.0.0");

        In(app, "cat /data/f").ShouldBe("mine");
        app.Volumes().ShouldBe([Volume(app, 1)]);
    }

    // Somebody removed the volume, or this is another server under the old name.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]     // a version somebody started by hand, without the folder
    public async Task FilesThatAreGone_AreNotReplacedByAnEmptyFolder_UntilAPersonSaysSo(bool isRunning)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0");
        app.KnownFiles = $"/other {Volume(app, 9)}\n{Folder} {Volume(app, 1)}";
        Docker("rm", "-f", app.ContainerName);
        Docker("volume", "rm", Volume(app, 1)).ExitCode.ShouldBe(0);
        if (isRunning) Docker("run", "-d", "--name", app.ContainerName, BuiltImage, "sleep", "600").ExitCode.ShouldBe(0);

        await RefusedAsync(app, PublishFailureCodes.KeptFilesGone, null);

        app.Volumes().ShouldBeEmpty("nothing was made");
        app.ContainersOf().ShouldBe(isRunning ? [app.ContainerName] : []);

        app.KnownFiles = null;
        await DeployedAsync(app, "2.0.0");
    }

    // The newest was removed together with the container, and the one of the version before is still there.
    [Fact]
    public async Task AnOlderVolume_IsNotTakenInPlaceOfTheNewest()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0");
        await DeployedAsync(app, "2.0.0");
        app.KnownFiles = $"{Folder} {Volume(app, 2)}\n{Folder} {Volume(app, 1)}";
        Docker("rm", "-f", app.ContainerName);
        Docker("volume", "rm", Volume(app, 2)).ExitCode.ShouldBe(0);

        var run = await RefusedAsync(app, PublishFailureCodes.KeptFilesGone, null);

        run.Output.ShouldContain($"There are older ones, in {Volume(app, 1)}");
        app.Volumes().ShouldBe([Volume(app, 1)]);
        app.ContainersOf().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]      // runs here already, without a folder
    [InlineData(true, true, false)]      // its files are here, whatever Squid knows
    public async Task FilesOnAnotherServer_AreNotReplacedByAnEmptyFolder(bool isRunning, bool keepsHere, bool isRefused)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp(keepsHere ? Folder : null);

        if (isRunning) await DeployedAsync(app, "1.0.0");
        var before = app.Volumes();
        (app.KeepFolder, app.FilesElsewhere, app.ServerName) = (Folder, $"/other nowhere\n{Folder} Office server", "New server");

        if (!isRefused)
        {
            await DeployedAsync(app, "2.0.0");
            return;
        }

        var run = await RefusedAsync(app, PublishFailureCodes.KeptFilesElsewhere, null);

        run.Output.ShouldContain("are on the server 'Office server' and not on 'New server'");
        app.Volumes().ShouldBe(before);
        if (isRunning) (await app.GetAsync("/")).ShouldBe("1.0.0");
    }

    [Fact]
    public async Task TheServer_IsToldWhichVolumesThereAre()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        Reported(app, await app.DeployAsync(new DockerfileRecipe(), App("1.0.0"), "1.0.0")).ShouldBe([Volume(app, 1)]);
        Reported(app, await app.DeployAsync(new DockerfileRecipe(), App("2.0.0"), "2.0.0")).ShouldBe([Volume(app, 1), Volume(app, 2)]);
        Reported(app, await app.DeployAsync(new DockerfileRecipe(), App("3.0.0"), "3.0.0")).ShouldBe([Volume(app, 2), Volume(app, 3)]);
    }

    // The script of the button on the app's page, on the real Docker. What another app has, or this one in another environment, is out of its reach.
    [Fact]
    public async Task APersonDeletesFiles_OnlyOnceNoContainerHasThem_AndOnlyThoseOfTheApp()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0");
        In(app, "head -c 3000000 /dev/zero > /data/f");
        await DeployedAsync(app, "2.0.0");

        var inUse = await OnServerAsync(app, Volume(app, 2), delete: false);
        (inUse.State, inUse.UsedBy.Single(), inUse.Size).ShouldBe((KeptFilesAnswer.Present, app.ContainerName, "3MB"));

        (await OnServerAsync(app, Volume(app, 2), delete: true)).State.ShouldBe(KeptFilesAnswer.Used);
        Docker("stop", "-t", "0", app.ContainerName);
        (await OnServerAsync(app, Volume(app, 2), delete: true)).State.ShouldBe(KeptFilesAnswer.Used, "a stopped container still has them");
        (await OnServerAsync(app, Volume(app, 1), delete: true, environmentId: app.EnvironmentId + 1)).State.ShouldBe(KeptFilesAnswer.Foreign);
        app.Volumes().ShouldBe([Volume(app, 1), Volume(app, 2)]);

        (await OnServerAsync(app, Volume(app, 1), delete: true)).State.ShouldBe(KeptFilesAnswer.Deleted);
        (await OnServerAsync(app, Volume(app, 1), delete: true)).State.ShouldBe(KeptFilesAnswer.Missing);
        app.Volumes().ShouldBe([Volume(app, 2)]);
    }

    private static Task<KeptFilesAnswer> OnServerAsync(PublishedApp app, string volume, bool delete, int? environmentId = null)
    {
        var server = new KeptFilesOnServer(new ThisComputer(), new ServiceMessageParser());
        var about = new ServerVolume { Volume = volume, ProjectId = app.ProjectId, EnvironmentId = environmentId ?? app.EnvironmentId };

        return delete ? server.DeleteAsync(new Machine { Name = "here" }, about, CancellationToken.None) : server.LookAsync(new Machine { Name = "here" }, about, CancellationToken.None);
    }

    private sealed class ThisComputer : ITargetScriptRunner
    {
        public Task<ScriptExecutionResult> RunAsync(Machine machine, string scriptBody, ScriptSyntax syntax, CancellationToken ct)
        {
            var run = Run("/bin/bash", ["-c", scriptBody], null, TimeSpan.FromMinutes(1));

            return Task.FromResult(new ScriptExecutionResult { Success = run.ExitCode == 0, ExitCode = run.ExitCode, LogLines = [.. run.Output.Split('\n')] });
        }
    }

    private static IReadOnlyList<string> Reported(PublishedApp app, ScriptRun run)
    {
        var report = KeptFilesReport.Read(new ServiceMessageParser(), run.Output.Split('\n'), app.ProjectId, app.EnvironmentId);

        report.ShouldNotBeNull(run.Describe("it has to say where the files are")).Folder.ShouldBe(Folder);

        return report.Volumes;
    }

    [Fact]
    public async Task WithoutItsContainer_AndSeveralFiles_NothingIsGuessed()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0");
        await DeployedAsync(app, "2.0.0");
        Docker("rm", "-f", app.ContainerName);

        var run = await RefusedAsync(app, PublishFailureCodes.KeptFilesUnclear, null);

        run.Output.ShouldContain($"{Volume(app, 2)}, {Volume(app, 1)}");
        app.Volumes().ShouldBe([Volume(app, 1), Volume(app, 2)]);
    }

    [Fact]
    public async Task AnAppThatStoppedKeepingFiles_LeavesThem_AndIsAskedBeforeItMixesThem()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();

        await DeployedAsync(app, "1.0.0");
        In(app, "echo mine > /data/f");

        app.KeepFolder = "";
        await DeployedAsync(app, "2.0.0");
        In(app, "test ! -e /data/f");
        app.Volumes().ShouldBe([Volume(app, 1)], "only a person deletes them");

        app.KeepFolder = Folder;
        await RefusedAsync(app, PublishFailureCodes.KeptFilesUnclear, null);

        (await app.GetAsync("/")).ShouldBe("2.0.0");
        app.Volumes().ShouldBe([Volume(app, 1)]);
    }

    [Fact]
    public async Task WhatIsNotThisApps_IsNeverTouched()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        // A name like this app's but no label, another app's label, another folder of this app.
        var (unlabelled, others, otherFolder) = (Volume(app, 7), $"{app.ContainerName}0-files-1", Volume(app, 5));

        try
        {
            Docker("volume", "create", unlabelled);
            Docker("volume", "create", "--label", $"squid.app={app.ContainerName}0", "--label", $"squid.files={Folder}", others);
            Docker("volume", "create", "--label", $"squid.app={app.ContainerName}", "--label", "squid.files=/other", otherFolder);

            foreach (var version in new[] { "1.0.0", "2.0.0", "3.0.0" }) await DeployedAsync(app, version);

            app.Volumes().ShouldBe(new[] { otherFolder, Volume(app, 9), Volume(app, 10) }.Order(StringComparer.Ordinal).ToArray(), "a number in use is never used again, whoever uses it");
            Docker("volume", "inspect", unlabelled, others).ExitCode.ShouldBe(0);
        }
        finally
        {
            foreach (var volume in new[] { unlabelled, others }) Docker("volume", "rm", volume);
        }
    }
}
