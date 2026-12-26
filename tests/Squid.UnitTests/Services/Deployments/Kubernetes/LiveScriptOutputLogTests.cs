using System;
using System.Collections.Concurrent;
using System.Linq;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.UnitTests.Support;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>What the server's own log says when output could not be handed on: a failure is worth a warning, a cancelled deployment is not one.</summary>
[Collection(GlobalStateSerialisedCollection.Name)]
public sealed class LiveScriptOutputLogTests : IDisposable
{
    private readonly ConcurrentQueue<LogEvent> _events = new();
    private readonly ILogger _previous = Log.Logger;

    public LiveScriptOutputLogTests()
    {
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(new Sink(_events)).CreateLogger();
    }

    public void Dispose() => Log.Logger = _previous;

    [Fact]
    public async Task NextBatch_ResumesLiveOutputWithTheFailedBatchFirst()
    {
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var shown = new ConcurrentQueue<string>();
        using var live = new LiveScriptOutput((lines, _) =>
        {
            if (++calls == 1)
            {
                failed.TrySetResult();
                throw new TimeoutException();
            }

            foreach (var line in lines) shown.Enqueue(line.Text);
            return Task.CompletedTask;
        }, CancellationToken.None);

        live.Add(new("first", false));
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        live.Add(new("last", true));
        (await live.EndAsync().WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();
        shown.ToArray().ShouldBe(["first", "last"]);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task ACancel_IsQuiet_AFailureIsNot(bool cancelled, int warnings)
    {
        using var stop = new CancellationTokenSource();
        using var live = new LiveScriptOutput((_, _) => throw new InvalidOperationException("the log cannot be written"), stop.Token);

        if (cancelled) stop.Cancel();
        else live.Add(new("a line", IsStdErr: false));

        (await live.EndAsync().WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeFalse();
        _events.Count(e => e.MessageTemplate.Text.StartsWith("[Deploy] Live log streaming failed for a process", StringComparison.Ordinal)).ShouldBe(warnings);
    }

    private sealed class Sink(ConcurrentQueue<LogEvent> events) : ILogEventSink
    {
        public void Emit(LogEvent logEvent) => events.Enqueue(logEvent);
    }
}
