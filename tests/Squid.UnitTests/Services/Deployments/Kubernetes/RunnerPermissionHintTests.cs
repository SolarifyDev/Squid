using System;
using System.IO;
using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Lifecycle.Handlers;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Models.Deployments.Execution;
using Squid.UnitTests.Support;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>A script that ran as the unprivileged account and failed with a permission error gets one line saying so and naming the setting that turns isolation off.</summary>
[Collection(GlobalStateSerialisedCollection.Name)]
public sealed class RunnerPermissionHintTests
{
    private static readonly RunnerIdentity Self = new(System.Environment.UserName, 0, 0, "/tmp");

    // === Pure decision ===

    [Theory]
    [InlineData("touch: cannot touch '/opt/app/x': Permission denied")]
    [InlineData("permission denied")]
    [InlineData("open /var/lib/x: EACCES")]
    [InlineData("chown: changing ownership of 'f': Operation not permitted")]
    [InlineData("permission denied while trying to connect to the Docker daemon socket at unix:///var/run/docker.sock")]
    public void Applies_ForEachPermissionSignal(string line) => RunnerPermissionHint.Applies(true, 1, new[] { "starting", line }).ShouldBeTrue();

    [Fact]
    public void DoesNotApply_WhenTheScriptSucceeded() => RunnerPermissionHint.Applies(true, 0, new[] { "Permission denied" }).ShouldBeFalse();

    [Fact]
    public void DoesNotApply_WhenIsolationWasOff() => RunnerPermissionHint.Applies(false, 1, new[] { "Permission denied" }).ShouldBeFalse();

    [Theory]
    [InlineData("deploy failed: connection refused")]
    [InlineData("error: namespaces \"x\" not found")]
    [InlineData("")]
    public void DoesNotApply_ToOtherFailures(string line) => RunnerPermissionHint.Applies(true, 1, new[] { line }).ShouldBeFalse();

    [Fact]
    public void DoesNotApply_ToNoOutput_OrNullLines()
    {
        RunnerPermissionHint.Applies(true, 1, Array.Empty<string>()).ShouldBeFalse();
        RunnerPermissionHint.Applies(true, 1, new string[] { null }).ShouldBeFalse();
    }

    [Fact]
    public void Message_NamesTheAccount_AndTheSettingExactly()
    {
        RunnerPermissionHint.Message.ShouldContain("'squid-runner'");
        RunnerPermissionHint.Message.ShouldContain("ScriptEnvironment:RunAsRunnerUser");
        RunnerPermissionHint.Message.ShouldContain("false");
    }

    // === Through the real runner ===

    private static async Task<ScriptExecutionResult> RunAsync(LocalProcessRunner runner, string script)
    {
        var dir = Path.Combine(Path.GetTempPath(), "squid-hint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            return await runner.RunAsync("bash", $"-c \"{script}\"", dir, CancellationToken.None);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Runner_AsTheAccount_FailureWithPermissionError_AppendsTheHintOnce_AfterTheScriptOutput()
    {
        var result = await RunAsync(new LocalProcessRunner(null, () => Self with { Uid = (uint)IdOf("-u"), Gid = (uint)IdOf("-g") }), "echo cannot write: Permission denied; exit 1");

        result.Success.ShouldBeFalse();
        result.LogLines.Count(l => l == RunnerPermissionHint.Message).ShouldBe(1);
        result.LogLines.Last().ShouldBe(RunnerPermissionHint.Message);
        result.StderrLines.ShouldNotContain(RunnerPermissionHint.Message);
    }

    [Fact]
    public async Task Runner_AsTheAccount_SuccessOrOtherFailure_NoHint()
    {
        var runner = new LocalProcessRunner(null, () => Self with { Uid = (uint)IdOf("-u"), Gid = (uint)IdOf("-g") });

        (await RunAsync(runner, "echo Permission denied; exit 0")).LogLines.ShouldNotContain(RunnerPermissionHint.Message);
        (await RunAsync(runner, "echo boom; exit 2")).LogLines.ShouldNotContain(RunnerPermissionHint.Message);
    }

    [Fact]
    public async Task Runner_WithoutIsolation_NoHint_EvenOnAPermissionError()
    {
        var result = await RunAsync(new LocalProcessRunner(null, () => null), "echo Permission denied; exit 1");

        result.Success.ShouldBeFalse();
        result.LogLines.ShouldNotContain(RunnerPermissionHint.Message);
    }

    [Fact]
    public async Task Runner_OptedOut_NoHint()
    {
        var runner = new LocalProcessRunner(new Squid.Core.Settings.Scripts.ScriptEnvironmentSetting { RunAsRunnerUser = false }, () => Self);

        (await RunAsync(runner, "echo Permission denied; exit 1")).LogLines.ShouldNotContain(RunnerPermissionHint.Message);
    }

    // === Seam: runner -> strategy -> the task log ===

    [Fact]
    public async Task Hint_ReachesTheTaskLog_ThroughTheStrategyAndTheActivityLogger()
    {
        var runner = new LocalProcessRunner(null, () => Self with { Uid = (uint)IdOf("-u"), Gid = (uint)IdOf("-g") });
        var strategy = new LocalProcessExecutionStrategy(Mock.Of<ICalamariPayloadBuilder>(), runner);

        var request = new ScriptExecutionRequest
        {
            Machine = new Machine { Name = "local" },
            ScriptBody = "echo 'mkdir: cannot create directory: Permission denied'; exit 1",
            ExecutionMode = ExecutionMode.DirectScript,
            Syntax = ScriptSyntax.Bash,
            ReleaseVersion = "1.0.0",
            Variables = new List<Message.Models.Deployments.Variable.VariableDto>()
        };

        var result = await strategy.ExecuteScriptAsync(request, CancellationToken.None);

        var writer = new Mock<IDeploymentLogWriter>();
        var captured = new List<ServerTaskLogWriteEntry>();

        writer.Setup(w => w.AddLogsAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<ServerTaskLogWriteEntry>>(), It.IsAny<CancellationToken>()))
            .Callback<int, IReadOnlyCollection<ServerTaskLogWriteEntry>, CancellationToken>((_, entries, _) => captured.AddRange(entries))
            .Returns(Task.CompletedTask);

        var logger = new DeploymentActivityLogger(writer.Object);
        logger.Initialize(new DeploymentTaskContext { ServerTaskId = 1 });

        await logger.HandleAsync(new DeploymentStartingEvent(new DeploymentEventContext()), CancellationToken.None);
        await logger.HandleAsync(new ScriptOutputReceivedEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "local", ActionSortOrder = 0, ScriptResult = result }), CancellationToken.None);

        captured.Select(e => e.MessageText).ShouldContain(RunnerPermissionHint.Message);
    }

    private static int IdOf(string flag)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("id", flag) { RedirectStandardOutput = true })!;
        var text = p.StandardOutput.ReadToEnd();

        p.WaitForExit();

        return int.Parse(text.Trim());
    }
}
