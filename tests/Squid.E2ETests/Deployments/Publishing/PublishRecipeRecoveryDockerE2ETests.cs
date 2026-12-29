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

/// <summary>What is online after a deployment that was stopped halfway or failed. Fidelity tier: HIGH, see <see cref="PublishRecipeDockerTest"/>.</summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public class PublishRecipeRecoveryDockerE2ETests : PublishRecipeDockerTest
{
    [Fact]
    public async Task AFailedDeploy_NeverRemovesAnImage()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("one"), version: "1.0.0")).ExitCode.ShouldBe(0);
        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("two", command: "[\"sh\",\"-c\",\"exit 1\"]"), version: "2.0.0")).ExitCode.ShouldNotBe(0);

        app.ImageTags().Order().ToArray().ShouldBe(["1.0.0", "2.0.0"]);
    }

    [Fact]
    public async Task KilledOutrightAfterTheRunningVersionWasStopped_TheNextDeployStartsItAgain_BeforeAnythingElse()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two"), app.NewShim(s => s.PauseAfter = "stop"), "2.0.0");

        await running.WaitUntilPausedAsync();
        app.IsRunning(app.ContainerName).ShouldBeFalse("the old version was stopped, and the script has not yet renamed it");
        running.Kill();

        app.ContainersOf().ShouldBe([app.ContainerName], "killed between stopping and renaming: the old container is left stopped under the live name");
        app.IsRunning(app.ContainerName).ShouldBeFalse();

        var next = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-three"), version: "3.0.0");

        next.ExitCode.ShouldBe(0, next.Describe("the next deploy must recover and then deploy"));
        next.Output.ShouldContain("found stopped", Case.Sensitive, next.Describe("recovery must start the stopped live container first"));
        (await app.GetAsync("/")).ShouldBe("version-three");
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    [Fact]
    public async Task KilledOutrightAfterTheRunningVersionWasStopped_AndTheNextDeployFails_TheOldVersionIsServingAgain()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two"), app.NewShim(s => s.PauseAfter = "stop"), "2.0.0");

        await running.WaitUntilPausedAsync();
        running.Kill();

        var next = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-three", command: "[\"sh\",\"-c\",\"exit 1\"]"), version: "3.0.0");

        next.ExitCode.ShouldNotBe(0);
        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/")).ShouldBe("version-one", "recovery brought the stopped version back even though the new deploy then failed");
    }

    [Fact]
    public async Task StoppedAfterTheRunningVersionWasStopped_ThePreviousOneIsRestored_ByTheTrap()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two"), app.NewShim(s => s.PauseAfter = "stop"), "2.0.0");

        await running.WaitUntilPausedAsync();

        var ended = running.Terminate();

        ended.ExitCode.ShouldBe(143, ended.Describe("SIGTERM ends the script with 143 after its trap ran"));
        ended.Output.ShouldContain("restoring the previous version", Case.Sensitive, ended.Describe("the trap must say it put the old version back"));
        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/")).ShouldBe("version-one");
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    [Fact]
    public async Task StoppedWhileWaitingForTheNewVersionOnTheRealPort_ThePreviousOneIsRestored_AndTheNewOneRemoved()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two"), app.NewShim(s => { s.PauseAfter = "run"; s.PauseNth = 2; }), "2.0.0");

        await running.WaitUntilPausedAsync();
        app.ContainersOf().ShouldBe([app.ContainerName, app.ContainerName + "-previous"], "mid-swap: the new container is live and the old one is kept stopped as -previous");

        var ended = running.Terminate();

        ended.ExitCode.ShouldBe(143);
        ended.Output.ShouldContain("restoring the previous version", Case.Sensitive, ended.Describe("the log says it, although the script was starting a container and keeps what that prints from the log"));
        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/")).ShouldBe("version-one");
        app.ContainersOf().ShouldBe([app.ContainerName], "the new container and -previous are both gone: the old one is back under the live name");
    }

    [Fact]
    public async Task StoppedWhenNobodyReadsItsOutputAnyMore_ThePreviousOneIsRestoredAllTheSame()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two"), app.NewShim(s => (s.PauseAfter, s.PauseNth, s.LosesItsReader) = ("run", 2, true)), "2.0.0");

        await running.WaitUntilPausedAsync();
        app.ContainersOf().ShouldContain(app.ContainerName + "-previous");
        app.IsRunning(app.ContainerName + "-previous").ShouldBeFalse("the old version is down, so only going back brings it up again");
        await Task.Delay(2000);
        running.Terminate().ExitCode.ShouldBe(143);

        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/")).ShouldBe("version-one");
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    // A container that comes after going back has begun could take the name the old one is getting back.
    [Fact]
    public async Task StoppedWhileDockerStillStartsTheNewVersion_GoingBackWaitsForDocker()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        var shim = app.NewShim(s => (s.PauseAfter, s.PauseNth, s.PauseSeconds) = ("run", 2, 5));
        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two"), shim, "2.0.0");

        await running.WaitUntilPausedAsync();

        var ended = running.TerminateByName();

        ended.ExitCode.ShouldBe(143, ended.Describe("SIGTERM ends the script with 143 after its trap ran"));

        var commands = shim.Arguments.Split('\n').ToList();
        var started = commands.FindLastIndex(c => c.StartsWith("run "));

        started.ShouldBeGreaterThan(0);
        commands[started + 1].ShouldBe(DockerShim.PauseEnded, "no docker command of going back runs beside the one that still starts the new version");
        commands.Skip(started + 2).ShouldContain($"rename {app.ContainerName}-previous {app.ContainerName}");
        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/")).ShouldBe("version-one");
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    // No signal at all: what ends the script is its own next line.
    [Fact]
    public async Task WhenItsReaderIsGone_AndItWritesItsNextLine_ThePreviousOneIsRestoredAllTheSame()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        // The new version dies on the real port while nobody reads any more; showing its log is the first thing the script writes after that.
        var shim = app.NewShim(s => (s.StopAfterRun, s.PauseAfter, s.PauseNth, s.PauseSeconds, s.LosesItsReader) = (2, "run", 2, 3, true));
        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two"), shim, "2.0.0");
        var ended = await running.WaitForExitAsync();

        ended.ExitCode.ShouldNotBe(0);
        shim.Arguments.ShouldContain(DockerShim.PauseEnded);
        shim.Arguments.ShouldNotContain($"logs --tail 40 {app.ContainerName}\n", Case.Sensitive, "it ended at the line before the log, so it was the write that ended it");
        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/")).ShouldBe("version-one");
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    [Fact]
    public async Task KilledOutrightWhileTheNewVersionIsHealthy_TheNextDeployConfirmsItBeforeRemovingThePreviousOne()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two"), app.NewShim(s => { s.PauseAfter = "run"; s.PauseNth = 2; }), "2.0.0");

        await running.WaitUntilPausedAsync();
        running.Kill();

        app.ContainersOf().ShouldBe([app.ContainerName, app.ContainerName + "-previous"], "killed mid-swap: both are left");

        var next = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-three"), version: "3.0.0");

        next.ExitCode.ShouldBe(0, next.Describe("the next deploy settles the interrupted swap and goes on"));
        (await app.GetAsync("/")).ShouldBe("version-three");
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    [Fact]
    public async Task KilledOutrightWhileTheNewVersionIsNotHealthy_TheNextDeployRestoresThePreviousOne_NeverDeletingTheLastKnownGood()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        // The new version starts on the real port and is then stopped, so it is live but dead; the script is killed while it waits for it.
        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two"), app.NewShim(s => { s.StopAfterRun = 2; s.PauseAfter = "run"; s.PauseNth = 2; }), "2.0.0");

        await running.WaitUntilPausedAsync();
        running.Kill();

        app.ContainersOf().ShouldBe([app.ContainerName, app.ContainerName + "-previous"]);

        // The next deploy fails at its own candidate check; what matters is that recovery already put the last known-good version back.
        var next = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-three", command: "[\"sh\",\"-c\",\"exit 1\"]"), version: "3.0.0");

        next.ExitCode.ShouldNotBe(0);
        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/")).ShouldBe("version-one", "the previous container was the last known-good and must have been restored, not deleted");
    }

    [Fact]
    public async Task ANewVersionThatPassesTheCandidateCheckButDiesOnTheRealPort_IsReplacedByThePreviousOne()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        // The shim stops the container the second docker run (the real-port one) started: the candidate was fine, the real one is not.
        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two"), app.NewShim(s => s.StopAfterRun = 2), "2.0.0");
        var ended = await running.WaitForExitAsync();

        ended.ExitCode.ShouldNotBe(0, ended.Describe("a new version that dies on the real port must fail the deployment"));
        ended.Output.ShouldContain("Any previous version is being restored", Case.Sensitive, ended.Describe("the real-port health check must have noticed"));
        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/")).ShouldBe("version-one", "the previous version is serving again");
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    // Whatever went on alone would change the containers under the next deployment.
    [Fact]
    public async Task KilledOutrightWhileGoingBack_NothingGoesOnWithoutTheScript()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        // The first rename puts the old container aside, the second gives it its name back.
        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two"), app.NewShim(s => (s.StopAfterRun, s.PauseAfter, s.PauseNth) = (2, "rename", 2)), "2.0.0");

        await running.WaitUntilPausedAsync();
        running.Kill();

        app.IsRunning(app.ContainerName).ShouldBeFalse("it was killed before it started the old container again");

        var next = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-three", command: "[\"sh\",\"-c\",\"exit 1\"]"), version: "3.0.0");

        next.ExitCode.ShouldNotBe(0);
        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/")).ShouldBe("version-one");
    }
}
