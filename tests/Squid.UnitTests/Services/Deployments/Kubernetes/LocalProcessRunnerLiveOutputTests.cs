using System;
using System.IO;
using System.Linq;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Message.Constants;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>The real <see cref="LocalProcessRunner"/> starting real processes: their output is handed on while they run, whole and in order, and whoever stores the result knows whether that worked.</summary>
public sealed class LocalProcessRunnerLiveOutputTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(20);

    private readonly List<ScriptOutputLine> _shown = new();

    private Task Show(IReadOnlyList<ScriptOutputLine> lines, CancellationToken ct)
    {
        lock (_shown) _shown.AddRange(lines);

        return Task.CompletedTask;
    }

    private static Task<ScriptExecutionResult> RunAsync(string script, ScriptOutputSink sink, TimeSpan? timeout = null) => new LocalProcessRunner().RunAsync("bash", $"-c \"{script}\"", Path.GetTempPath(), CancellationToken.None, timeout, outputSink: sink);

    [Fact]
    public async Task ALine_IsShownWhileTheProcessStillRuns()
    {
        if (OperatingSystem.IsWindows()) return;

        var goOn = Path.Combine(Path.GetTempPath(), $"squid-live-{Guid.NewGuid():N}");
        var first = new TaskCompletionSource();

        try
        {
            // The process ends only after its first line was seen: were it shown at the end, neither would ever happen.
            var running = RunAsync($"echo first; while [ ! -e {goOn} ]; do sleep 0.05; done; echo last", (lines, ct) => { first.TrySetResult(); return Show(lines, ct); }, Soon);

            await first.Task.WaitAsync(Soon);
            running.IsCompleted.ShouldBeFalse();
            await File.WriteAllTextAsync(goOn, string.Empty);

            (await running).OutputStreamed.ShouldBeTrue();
            _shown.Select(l => l.Text).ShouldBe(["first", "last"]);
        }
        finally
        {
            File.Delete(goOn);
        }
    }

    [Fact]
    public async Task EveryLine_IsShownOnceAndInOrder_BlankOnesToo()
    {
        if (OperatingSystem.IsWindows()) return;

        var result = await RunAsync("for i in $(seq 1 3000); do echo line-$i; done; echo; echo end", Show);

        result.OutputStreamed.ShouldBeTrue();
        _shown.Select(l => l.Text).ShouldBe(result.LogLines);
        _shown.Count.ShouldBe(3002);
    }

    [Fact]
    public async Task FailedStream_PreservesTheCommitStateForBulkRecovery()
    {
        if (OperatingSystem.IsWindows()) return;

        var result = await RunAsync("echo one; echo two", (lines, _) =>
        {
            if (lines[0].Text == "one") lines[0].Committed = true;
            throw new InvalidOperationException("lost acknowledgement");
        });

        result.OutputStreamed.ShouldBeFalse();
        result.UnacknowledgedOutput.Where(l => !l.Committed).Select(l => l.Text).ShouldBe(["two"]);
    }

    [Fact]
    public async Task AnErrorLine_IsShownAsOne()
    {
        if (OperatingSystem.IsWindows()) return;

        await RunAsync("echo wrong >&2", Show);

        _shown.ShouldHaveSingleItem().ShouldBe(new ScriptOutputLine("wrong", IsStdErr: true));
    }

    [Fact]
    public async Task WhatAStoppedProcessPrinted_IsShown()
    {
        if (OperatingSystem.IsWindows()) return;

        var result = await RunAsync("echo before; sleep 30", Show, TimeSpan.FromSeconds(1));

        result.ExitCode.ShouldBe(ScriptExitCodes.Timeout);
        result.OutputStreamed.ShouldBeTrue();
        _shown.Select(l => l.Text).ShouldBe(["before"]);
    }

    // Nobody listens, or showing fails: the result says so and carries everything, to be stored at the end.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OutputThatWasNotShown_IsInTheResult_AndSaidNotToBeShown(bool fails)
    {
        if (OperatingSystem.IsWindows()) return;

        ScriptOutputSink sink = fails ? (_, _) => throw new InvalidOperationException("the log cannot be written") : null;

        var result = await RunAsync("echo one; echo two", sink);

        result.Success.ShouldBeTrue();
        result.OutputStreamed.ShouldBeFalse();
        result.LogLines.ShouldBe(["one", "two"]);
    }
}
