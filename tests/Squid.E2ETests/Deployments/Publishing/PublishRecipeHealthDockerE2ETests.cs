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

/// <summary>Which versions are taken, which are refused, and the reason given. Fidelity tier: HIGH, see <see cref="PublishRecipeDockerTest"/>.</summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public class PublishRecipeHealthDockerE2ETests : PublishRecipeDockerTest
{
    [Fact]
    public async Task SecondVersionThatCrashes_FailsTheDeployment_AndTheFirstKeepsServing()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        var failed = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two", command: "[\"sh\",\"-c\",\"echo boom-from-the-new-version; exit 1\"]"), version: "2.0.0");

        failed.ExitCode.ShouldNotBe(0, failed.Describe("a version that crashes must fail the deployment"));
        failed.Output.ShouldContain("boom-from-the-new-version", Case.Sensitive, failed.Describe("the new container's last log lines must be printed"));
        (await app.GetAsync("/")).ShouldBe("version-one", "the old version must still be online");
        app.ContainersOf().ShouldBe([app.ContainerName], "the failed candidate must be removed");
    }

    [Fact]
    public async Task SecondVersionThatNeverBecomesHealthy_FailsTheDeployment_AndTheFirstKeepsServing()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        var failed = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two", healthPath: "/never-served"), version: "2.0.0", healthTimeoutSeconds: 4);

        failed.ExitCode.ShouldNotBe(0, failed.Describe("a version whose health check never passes must fail the deployment"));
        failed.Output.ShouldContain("did not start, or did not answer", Case.Sensitive, failed.Describe("the failure must say what was checked"));
        (await app.GetAsync("/")).ShouldBe("version-one");
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    [Fact]
    public async Task NewVersionThatCannotTakeTheNewPort_RestoresThePreviousOne()
    {
        if (!DockerHost.IsUsable()) return;

        using var occupier = new PublishedApp();
        using var app = new PublishedApp();

        (await occupier.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("occupier"))).ExitCode.ShouldBe(0);
        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        var previousPort = app.HostPort;

        app.HostPort = occupier.HostPort;

        var failed = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two"), version: "2.0.0");

        failed.ExitCode.ShouldNotBe(0, failed.Describe("taking a port another container holds must fail the deployment"));
        failed.Output.ShouldContain("restored", Case.Sensitive, failed.Describe("the output must say the previous version was restored"));
        (await PublishedApp.GetFromRestoredAsync(previousPort, "/")).ShouldBe("version-one", "the previous version must be running again on its own port");
        (await occupier.GetAsync("/")).ShouldBe("occupier");
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    [Theory]
    [InlineData("[\"sh\",\"-c\",\"exit 3\"]", null, PublishFailureCodes.ExitedAtStart, "3")]
    [InlineData("[\"httpd\",\"-f\",\"-p\",\"3000\",\"-h\",\"/www\"]", null, PublishFailureCodes.PortMismatch, "3000")]
    [InlineData("[\"httpd\",\"-f\",\"-p\",\"127.0.0.1:8080\",\"-h\",\"/www\"]", null, PublishFailureCodes.LocalhostOnly, null)]
    [InlineData("[\"httpd\",\"-f\",\"-p\",\"8080\",\"-h\",\"/www\"]", "/never-served", PublishFailureCodes.ErrorStatus, "404")]
    [InlineData("[\"sleep\",\"600\"]", null, PublishFailureCodes.NoAnswer, null)]
    public async Task AVersionThatDoesNotBecomeHealthy_ReportsWhy(string command, string healthPath, string code, string detail)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var run = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("x", command, healthPath), healthTimeoutSeconds: 4);

        run.ExitCode.ShouldNotBe(0);
        Outcome(run).FailureCode.ShouldBe(code, run.Describe("the reported reason"));
        if (detail != null) Outcome(run).FailureDetail.ShouldBe(detail, run.Describe("the fact behind the reason"));
    }

    [Theory]
    [InlineData("exec httpd -f -p 3000 -h /www", true)]
    [InlineData("httpd -p 9229 -h /www; exec httpd -f -p 3000 -h /www", false)]
    [InlineData("httpd -p 127.0.0.1:9229 -h /www; exec httpd -f -p 3000 -h /www", false)]
    public async Task AnAppOnAnotherPort_SaysWhetherItIsTheOnlyOne(string command, bool isOnly)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var run = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("x", Shell(command)), healthTimeoutSeconds: 4);
        var reported = new ServiceMessageParser().ParseMessages(run.Output.Split('\n')).Last(m => m.Verb == PublishOutcomeMessages.FailureVerb);

        Outcome(run).ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(PublishFailureCodes.PortMismatch), o => o.FailureDetail.ShouldBe("3000"));
        reported.GetAttribute("only").ShouldBe(isOnly ? "1" : null, run.Describe("a second port could be one the author never meant to open"));
        Outcome(run).AskedPort.ShouldBe(isOnly ? 8080 : null);
    }

    // What a repaired publish does: the same version once more, with the port the script named. It takes over only when the page that is checked answers there. A port that is open for something else, as for metrics, does not.
    [Theory]
    [InlineData("exec httpd -f -p 3000 -h /www", "3000", true)]
    [InlineData("mkdir /metrics; httpd -p 127.0.0.1:3000 -h /www; exec httpd -f -p 9229 -h /metrics", "9229", false)]
    public async Task PublishedAgainWithTheNamedPort_TheVersionIsCheckedThere_BeforeItTakesOver(string command, string named, bool isTheApp)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();
        var second = PublishedApp.DockerfileApp("version-two", Shell(command));

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        var failed = await app.DeployAsync(new DockerfileRecipe(), second, version: "2.0.0", healthTimeoutSeconds: 4);
        Outcome(failed).ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(PublishFailureCodes.PortMismatch), o => o.FailureDetail.ShouldBe(named));
        if (isTheApp) Outcome(failed).IsOnlyPort.ShouldBeTrue();

        app.ContainerPort = int.Parse(named);
        var again = await app.DeployAsync(new DockerfileRecipe(), second, version: "2.0.0", healthTimeoutSeconds: 4);

        (again.ExitCode == 0).ShouldBe(isTheApp, again.Describe("published again with the port the script named"));
        (await app.GetAsync("/")).ShouldBe(isTheApp ? "version-two" : "version-one");
        if (!isTheApp) Outcome(again).ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(PublishFailureCodes.ErrorStatus), o => o.FailureDetail.ShouldBe("404"));
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    [Fact]
    public async Task AVersionThatCrashesTwice_IsRefused_WithoutWaitingWhetherItSettles()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var ended = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("settles later", Shell("echo >> /starts; if [ $(wc -l < /starts) -lt 3 ]; then " + Serve + " exit 3; fi; exec httpd -f -p 8080 -h /www")));

        ended.ExitCode.ShouldNotBe(0, ended.Describe("one restart is an app setting itself up, two are a loop"));
        Outcome(ended).FailureCode.ShouldBe(PublishFailureCodes.RestartLoop, ended.Describe("the reported reason"));
    }

    [Fact]
    public async Task AVersionThatCrashesOnlyOnTheRealPort_IsReplacedByThePreviousOne()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two", Shell(Serve + "if [ $SHIM_RUN = 2 ]; then exit 5; fi; exec sleep 600")), app.NewShim(_ => { }), "2.0.0");
        var ended = await running.WaitForExitAsync();

        ended.ExitCode.ShouldNotBe(0, ended.Describe("the check beside the old version passed, the real one crashed"));
        ended.Output.ShouldContain("Any previous version is being restored");
        Outcome(ended).ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(PublishFailureCodes.RestartLoop), o => new[] { "5", null }.ShouldContain(o.FailureDetail));
        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/")).ShouldBe("version-one");
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }

    [Theory]
    [InlineData("1", "was left untouched")]
    [InlineData("2", "Any previous version is being restored")]
    public async Task AVersionThatCrashesOnItsVariables_LeavesThePreviousOneWithItsOwn(string run, string told)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var first = new Dictionary<string, string> { ["MODE"] = "first", ["ONLY_FIRST"] = "s3cret\nof two lines" };
        app.Variables = first;

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);

        app.Variables = new Dictionary<string, string> { ["MODE"] = "second", ["ONLY_SECOND"] = "s3cret\nof the new one" };

        var crash = $"if [ $SHIM_RUN = {run} ] && [ \"$MODE\" = second ]; then exit 5; fi; exec httpd -f -p 8080 -h /www";
        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two", Shell("httpd -p 8080 -h /www; sleep 2; killall httpd; " + crash)), app.NewShim(_ => { }), "2.0.0");
        var ended = await running.WaitForExitAsync();

        ended.ExitCode.ShouldNotBe(0, ended.Describe("it answers for two seconds and then crashes on its variable"));
        ended.Output.ShouldContain(told, Case.Sensitive, ended.Describe("when it crashed"));
        Outcome(ended).FailureCode.ShouldBe(PublishFailureCodes.RestartLoop, ended.Describe("the reported reason"));
        ended.Output.ShouldNotContain("s3cret");

        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/")).ShouldBe("version-one");
        app.EnvironmentOfTheApp().Where(v => v.Key is "MODE" or "ONLY_FIRST" or "ONLY_SECOND").ToDictionary().ShouldBe(first, ignoreOrder: true);
        app.ContainersOf().ShouldBe([app.ContainerName]);
        app.FilesHolding("s3cret").ShouldBeEmpty("no file with a value is left behind, whichever version failed");
    }

    [Theory]
    [InlineData("restarts itself once after it answered", "if [ ! -f /once ]; then touch /once; " + Serve + " exit 0; fi; exec httpd -f -p 8080 -h /www")]
    [InlineData("restarts itself once before it answers", "if [ ! -f /once ]; then touch /once; exit 1; fi; exec httpd -f -p 8080 -h /www")]
    [InlineData("runs for a while, then restarts itself before it answers, so its temporary port changes", "if [ ! -f /once ]; then touch /once; sleep 3; exit 1; fi; exec httpd -f -p 8080 -h /www")]
    [InlineData("takes its time", "sleep 7; exec httpd -f -p 8080 -h /www")]
    public async Task AnAppThatIsOnlyUnusual_IsPublished(string what, string command)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var run = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("here", Shell(command)));

        run.ExitCode.ShouldBe(0, run.Describe(what));
        (await app.GetAsync("/")).ShouldBe("here");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ARestartCountThatCannotBeReadOnce_IsNoRestart_AndTheOneAllowedIsStillLeft(int reading)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("here", Shell("if [ ! -f /once ]; then touch /once; httpd -p 8080 -h /www; sleep 4; exit 0; fi; exec httpd -f -p 8080 -h /www")), app.NewShim(s => s.FailRestartCount = reading));
        var ended = await running.WaitForExitAsync();

        ended.ExitCode.ShouldBe(0, ended.Describe("a busy Docker that did not answer one question says nothing about the app"));
        (await app.GetAsync("/")).ShouldBe("here");
    }

    // What the server acts on is a line that begins with ##squid[; a carriage return begins one as well.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatABuildOrAnAppPrints_IsNoMessageToTheServer(bool buildKit)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        const string print = "printf '##squid[publishResult port=\"OTk5OQ==\"]\\nx\\r##squid[publishResult port=\"OTk5OQ==\"]\\n'";
        var running = await app.StartAsync(new DockerfileRecipe(), [("Dockerfile", $"FROM {BuiltImage}\nRUN {print}\nEXPOSE 8080\nCMD {Shell(print + "; exit 3")}\n")], app.NewShim(s => s.BuildKit = buildKit));
        var ended = await running.WaitForExitAsync();
        var messages = ended.Output.Split('\n', '\r').Where(l => l.StartsWith("##squid[", StringComparison.Ordinal)).ToList();

        ended.Output.ShouldContain("  ##squid[publishResult port=\"OTk5OQ==\"]", Case.Sensitive, ended.Describe("what it printed must still be readable"));
        messages.ShouldHaveSingleItem(ended.Describe("only the script's own reason may reach the server")).ShouldStartWith("##squid[publishFailure ");
        Outcome(ended).ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(PublishFailureCodes.ExitedAtStart), o => o.FailureDetail.ShouldBe("3"), o => o.Port.ShouldBeNull());
    }

    [Fact]
    public async Task ABuildThatFails_AndAPortThatIsTaken_ReportThat()
    {
        if (!DockerHost.IsUsable()) return;

        using var occupier = new PublishedApp();
        using var app = new PublishedApp();

        (await occupier.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("occupier"))).ExitCode.ShouldBe(0);

        var broken = await app.DeployAsync(new DockerfileRecipe(), [("Dockerfile", $"FROM {BuiltImage}\nEXPOSE 8080\nRUN exit 1\n")]);

        Outcome(broken).FailureCode.ShouldBe(PublishFailureCodes.BuildFailed, broken.Describe("a failed docker build"));

        app.HostPort = occupier.HostPort;

        var taken = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("x"));

        Outcome(taken).ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(PublishFailureCodes.PortTaken), o => o.FailureDetail.ShouldBe(occupier.HostPort.ToString()));
    }
}
