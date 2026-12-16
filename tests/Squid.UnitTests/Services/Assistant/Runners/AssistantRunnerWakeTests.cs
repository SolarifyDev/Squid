using Squid.Core.Services.Assistant.Runners;

namespace Squid.UnitTests.Services.Assistant.Runners;

public class AssistantRunnerWakeTests
{
    private readonly AssistantRunnerWake _wake = new();

    [Fact]
    public async Task ASignal_EndsTheWaitOfThatRunner_AtOnce()
    {
        var runner = Guid.NewGuid();
        var waiting = _wake.WaitAsync(runner, TimeSpan.FromSeconds(30), CancellationToken.None);

        await Task.Delay(50);
        _wake.Signal(runner);

        (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
    }

    [Fact]
    public async Task ASignalForAnotherRunner_WakesNothing()
    {
        var waiting = _wake.WaitAsync(Guid.NewGuid(), TimeSpan.FromMilliseconds(200), CancellationToken.None);

        _wake.Signal(Guid.NewGuid());

        (await waiting).ShouldBeFalse();
    }

    [Fact]
    public async Task ASignalThatCameWhileNobodyWaited_IsKeptForTheNextWait_AndPilesUpAsOne()
    {
        var runner = Guid.NewGuid();

        _wake.Signal(runner);
        _wake.Signal(runner);
        _wake.Signal(runner);

        (await _wake.WaitAsync(runner, TimeSpan.FromSeconds(5), CancellationToken.None)).ShouldBeTrue();
        (await _wake.WaitAsync(runner, TimeSpan.FromMilliseconds(100), CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task ANoSignal_TimesOut_AndCancellingTheCallerThrows()
    {
        (await _wake.WaitAsync(Guid.NewGuid(), TimeSpan.FromMilliseconds(50), CancellationToken.None)).ShouldBeFalse();

        using var cancelled = new CancellationTokenSource();

        cancelled.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => _wake.WaitAsync(Guid.NewGuid(), TimeSpan.FromSeconds(5), cancelled.Token));
    }
}
