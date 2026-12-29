using Shouldly;
using Squid.Message.Models.Publishing;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>An app of several parts whose deployment fails or is killed at any point: it is one version or the other, all of it. Fidelity tier: HIGH, see <see cref="PublishRecipeDockerTest"/>.</summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public class PublishRecipePartsRecoveryDockerE2ETests : PublishRecipePartsDockerTest
{
    // Version 2 of web, api and worker is web, api and mailer. Its docker commands, in order: builds; run mailer; run and remove the candidate; rename and stop api, run api; rename and stop worker; rename and stop web, run web; remove
    // web's previous container, then api's, then worker's. "Counts": the next deployment, which fails, leaves version 2 online, not 1.
    [Theory]
    [InlineData("build", 1, false)]
    [InlineData("run", 1, false)]
    [InlineData("run", 2, false)]
    [InlineData("rename", 1, false)]
    [InlineData("stop", 1, false)]
    [InlineData("run", 3, false)]
    [InlineData("rename", 2, false)]
    [InlineData("stop", 2, false)]
    [InlineData("rename", 3, false)]
    [InlineData("stop", 3, false)]
    [InlineData("run", 4, true)]
    [InlineData("restart_count", 0, true)]
    public async Task KilledOutright_TheNextDeployment_FindsOneWholeVersion(string command, int nth, bool counts)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "api", "worker");
        await DeployedAsync(app, "1.0.0");
        app.Parts = Parts("web", "api", "mailer");

        // Of removals, those of the candidate come first: once before it is started and once after, and once when the script begins.
        var (after, at) = command == "restart_count" ? ("rm", 4) : (command, nth);
        var running = await StartAsync(app, "2.0.0", s => { s.PauseAfter = after; s.PauseNth = at; });

        await running.WaitUntilPausedAsync();
        running.Kill();

        await FailingAsync(app);

        if (counts) ShouldBeOnline(app, "2.0.0", "api", "mailer");
        else ShouldBeOnline(app, "1.0.0", "api", "worker");

        await DeployedAsync(app, "4.0.0");
        ShouldBeOnline(app, "4.0.0", "api", "mailer");
    }

    // The public previous container goes first. Whatever happens to the new version after that, a version without its workers never comes back.
    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task KilledWhileCleaningUp_AndANewPartCrashesLater_TheNewVersionStaysTheOne(int removal)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "api", "worker");
        await DeployedAsync(app, "1.0.0");

        var running = await StartAsync(app, "2.0.0", s => { s.PauseAfter = "rm"; s.PauseNth = removal; });

        await running.WaitUntilPausedAsync();
        running.Kill();

        app.ContainersOf().ShouldNotContain(app.ContainerName + "-previous");
        Docker("kill", app.PartContainer("worker"));

        await FailingAsync(app);
        ShouldBeOnline(app, "2.0.0", "api", "worker");
    }

    // Somebody removed one of the containers that were put aside. The old version would be back without its worker, so the new one stays, as far as it came.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenAPartOfTheOldVersionIsGone_ItNeverComesBackWithoutIt(bool killed)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "api", "worker");
        await DeployedAsync(app, "1.0.0");

        var running = await StartAsync(app, "2.0.0", s => { s.PauseAfter = "run"; s.PauseNth = 4; });

        await running.WaitUntilPausedAsync();
        Docker("rm", "-f", app.PartContainer("api") + ".previous").ExitCode.ShouldBe(0);

        if (killed)
        {
            running.Kill();
            Docker("kill", app.PartContainer("worker"));
            await FailingAsync(app);
        }
        else
        {
            var ended = running.Terminate();

            ended.ExitCode.ShouldBe(143);
            ended.Output.ShouldContain("the previous version cannot be put back: the containers of its parts are gone (api)", Case.Sensitive, ended.Describe("the log says what is missing"));
            app.ContainersOf().ShouldContain(app.PartContainer("worker") + ".previous", "nothing is taken away");
            await FailingAsync(app);
        }

        ShouldBeOnline(app, "2.0.0", "api", "worker");
    }

    // The public part answers, and the version is still not one that runs.
    [Fact]
    public async Task KilledWhileWatching_AndAPartIsDown_TheNextDeploymentGoesBack()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "api", "worker");
        await DeployedAsync(app, "1.0.0");

        var running = await StartAsync(app, "2.0.0", s => { s.PauseAfter = "run"; s.PauseNth = 4; });

        await running.WaitUntilPausedAsync();
        running.Kill();
        Docker("kill", app.PartContainer("worker"));

        await FailingAsync(app);
        ShouldBeOnline(app, "1.0.0", "api", "worker");
    }

    [Theory]
    [InlineData("run", 3)]
    [InlineData("stop", 1)]
    public async Task AnAppThatHadOnePart_KilledBeforeItsPublicPartWasSwitched_IsThatOnePartAgain(string command, int nth)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        app.Parts = null;
        await DeployedAsync(app, "1.0.0", PublishedApp.DockerfileApp("1.0.0"));
        app.Parts = Parts("web", "api", "worker");

        var running = await StartAsync(app, "2.0.0", s => { s.PauseAfter = command; s.PauseNth = nth; });

        await running.WaitUntilPausedAsync();
        running.Kill();
        await FailingAsync(app);

        app.ContainersOf().ShouldBe([app.ContainerName]);
        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/")).ShouldBe("1.0.0");
    }

    [Theory]
    [InlineData("run", 1)]
    [InlineData("rename", 1)]
    [InlineData("run", 4)]
    public async Task Stopped_EverythingGoesBackAtOnce(string command, int nth)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "api", "worker");
        await DeployedAsync(app, "1.0.0");
        app.Parts = Parts("web", "api", "mailer");

        var running = await StartAsync(app, "2.0.0", s => { s.PauseAfter = command; s.PauseNth = nth; });

        await running.WaitUntilPausedAsync();

        var ended = running.Terminate();

        ended.ExitCode.ShouldBe(143);
        ended.Output.ShouldContain("everything goes back to how it was", Case.Sensitive, ended.Describe("the log says it, wherever the script was"));
        ShouldBeOnline(app, "1.0.0", "api", "worker");
        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/")).ShouldBe("1.0.0");
    }

    [Fact]
    public async Task StoppedWhenNobodyReadsItsOutputAnyMore_EverythingGoesBackAllTheSame()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "worker");
        await DeployedAsync(app, "1.0.0");

        var running = await StartAsync(app, "2.0.0", s => (s.PauseAfter, s.PauseNth, s.LosesItsReader) = ("run", 3, true));

        await running.WaitUntilPausedAsync();
        app.ContainersOf().ShouldContain(app.ContainerName + "-previous");
        app.IsRunning(app.ContainerName + "-previous").ShouldBeFalse("the old version is down, so only going back brings it up again");
        await Task.Delay(2000);
        running.Terminate().ExitCode.ShouldBe(143);

        ShouldBeOnline(app, "1.0.0", "worker");
        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/")).ShouldBe("1.0.0");
    }

    // command, whether it is new in this version, the reason, words of the log.
    [Theory]
    [InlineData("no-such-program", true, "unknown", "could not be started")]
    [InlineData("no-such-program", false, "unknown", "could not be started")]
    [InlineData("sh -c 'exit 7'", true, "exited_at_start", "did not keep running")]
    [InlineData("sh -c 'exit 7'", false, "exited_at_start", "did not keep running")]
    [InlineData("sh -c 'sleep 1; exit 0'", false, null, "did not keep running")]
    public async Task APartThatDoesNotRun_FailsTheDeployment_AndIsNamed(string command, bool isNew, string code, string words)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp(isNew ? ["web"] : ["web", "worker"]);
        if (isNew) app.Parts = Parts("web", "other");
        await DeployedAsync(app, "1.0.0");
        var before = app.Parts;

        app.Parts = Parts(isNew ? ["web", "other", "worker"] : ["web", "worker"]);
        app.Parts[^1].Command = command;
        var failed = await DeployAsync(app, "2.0.0");

        failed.ExitCode.ShouldNotBe(0);
        failed.Output.ShouldContain($"The part 'worker' {words}", Case.Sensitive, failed.Describe("it names the part"));
        Outcome(failed).Part.ShouldBe("worker", failed.Describe("what its script says is read"));
        if (code != null) Outcome(failed).FailureCode.ShouldBe(code, failed.Describe("the reason"));
        ShouldBeOnline(app, "1.0.0", before.Skip(1).Select(p => p.Name).ToArray());
    }

    [Fact]
    public async Task APartThatNeedsThePublicOneFirst_IsGivenTheTime()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "worker");
        app.Parts[1].Command = "sh -c 'wget -qO- http://web:8080/ready || exit 1; while :; do sleep 1; done'";
        (string, string)[] files = [.. FilesOf(app, "1.0.0"), ("app/web/www/ready", "yes")];

        await DeployedAsync(app, "1.0.0", files.Select(f => f.Item1 == "app/web/Dockerfile" ? (f.Item1, $"FROM {BuiltImage}\nCOPY www /www\nCMD [\"sh\",\"-c\",\"sleep 6; exec httpd -f -p 8080 -h /www\"]\n") : f).ToArray());

        ShouldBeOnline(app, "1.0.0", "worker");
    }

    [Fact]
    public async Task TheFirstVersionOfAnApp_ThatFails_LeavesNothing()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "worker");
        app.Parts[1].Command = "sh -c 'exit 7'";

        (await DeployAsync(app, "1.0.0")).ExitCode.ShouldNotBe(0);

        app.ContainersOf().ShouldBeEmpty();
        Docker("network", "inspect", app.ContainerName).ExitCode.ShouldNotBe(0);
    }

    // Its check fails, after the script has settled what it found.
    private static async Task FailingAsync(PublishedApp app)
    {
        var files = FilesOf(app, "3.0.0").Select(f => f.Path == "app/web/Dockerfile" ? (f.Path, Broken) : f).ToArray();
        var failed = await DeployAsync(app, "3.0.0", files);

        failed.ExitCode.ShouldNotBe(0, failed.Describe("version 3 cannot come online"));
        failed.Output.ShouldContain("The version that was running (if any) was left untouched", Case.Sensitive, failed.Describe("it got as far as the check"));
    }

    // What the script starts must not keep its output open: whoever runs the script would go on waiting for it.
    [Fact]
    public async Task EventsThatNeverCome_DoNotHoldUpTheDeployment()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp("web", "worker");

        var running = await StartAsync(app, "1.0.0", s => s.BeforeEvents = "exec sleep 180", [.. FilesOf(app, "1.0.0").Where(f => f.Path != "app/worker/Dockerfile"), ("app/worker/Dockerfile", Broken)]);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var ended = await running.WaitForExitAsync();

        ended.ExitCode.ShouldNotBe(0, ended.Describe("the worker ends at once"));
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(120), ended.Describe("docker events hangs for 180 seconds"));
    }
}
