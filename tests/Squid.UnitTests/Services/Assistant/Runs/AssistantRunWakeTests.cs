using System.Diagnostics;
using Squid.Core.Services.Assistant.Runs;

namespace Squid.UnitTests.Services.Assistant.Runs;

/// <summary>The signal that ends the worker's idle wait early: a signal wakes a wait at once, one sent while nobody waits is kept, many count as one, and silence ends the wait at its timeout.</summary>
public class AssistantRunWakeTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ASignal_EndsAWaitAtOnce_AndSaysSo()
    {
        var wake = new AssistantRunWake();
        var waiting = wake.WaitAsync(Long, CancellationToken.None);
        var clock = Stopwatch.StartNew();

        wake.Signal();

        (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task ASignalSentBeforeAnyoneWaits_IsKeptForTheNextWait()
    {
        var wake = new AssistantRunWake();

        wake.Signal();

        (await wake.WaitAsync(Long, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
    }

    [Fact]
    public async Task ManySignals_AreOneWake_TheNextWaitIsQuietAgain()
    {
        var wake = new AssistantRunWake();

        for (var i = 0; i < 5; i++) wake.Signal();

        (await wake.WaitAsync(Long, CancellationToken.None)).ShouldBeTrue();
        (await wake.WaitAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task WithNoSignal_TheWaitEndsAtItsTimeout_AndSaysItWasNotWoken()
    {
        var clock = Stopwatch.StartNew();

        (await new AssistantRunWake().WaitAsync(TimeSpan.FromMilliseconds(150), CancellationToken.None)).ShouldBeFalse();
        clock.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(120));
    }

    [Fact]
    public async Task CancellingTheToken_EndsTheWaitWithACancellation_NotAFalseAnswer()
    {
        using var cts = new CancellationTokenSource();
        var waiting = new AssistantRunWake().WaitAsync(Long, cts.Token);

        cts.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
