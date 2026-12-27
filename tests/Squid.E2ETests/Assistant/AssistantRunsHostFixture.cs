using Autofac;
using Microsoft.Extensions.DependencyInjection;
using Squid.Api.Assistant.Runs;
using Squid.Core.Services.Assistant.Runs;
using Squid.E2ETests.Infrastructure;

namespace Squid.E2ETests.Assistant;

/// <summary>The API host of the assistant's run tests with the wait between two tries of a model call replaced by one a test controls: short by default, so a run that is retried five times does not take half a minute, and long when a test needs the run to sit in its backoff. The worker's idle wait can be made longer too, see <see cref="StretchedRunWake"/>.</summary>
public class AssistantRunsHostFixture<TTestClass> : ApiHostE2EFixture<TTestClass>
{
    public RecordingRetryPacing Pacing { get; } = new();

    public StretchedRunWake Wake { get; } = new();

    protected override void RegisterHostOverrides(ContainerBuilder builder)
    {
        base.RegisterHostOverrides(builder);

        builder.RegisterInstance(Wake).As<IAssistantRunWake>().ExternallyOwned();
    }

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        base.ConfigureTestServices(services);

        services.AddSingleton<IAssistantRetryPacing>(Pacing);
    }
}

public sealed class RecordingRetryPacing : IAssistantRetryPacing
{
    private readonly object _lock = new();

    public TimeSpan Delay { get; set; } = TimeSpan.FromMilliseconds(20);

    public List<TimeSpan> Waits { get; } = [];

    public double Jitter() => 0;

    public Task DelayAsync(TimeSpan wait, CancellationToken ct)
    {
        lock (_lock) Waits.Add(wait);

        return Task.Delay(Delay, ct);
    }
}

/// <summary>The production wake, whose wait can be made so long that the worker finds a run only when it is woken, never by looking again by itself.</summary>
public sealed class StretchedRunWake : IAssistantRunWake
{
    private readonly AssistantRunWake _wake = new();
    private volatile bool _isStretched;
    private volatile bool _sleepsLong;

    private static readonly TimeSpan Stretched = TimeSpan.FromMinutes(30);

    /// <summary>The worker has nothing to do and will not look again by itself for a long time.</summary>
    public bool SleepsLong => _sleepsLong;

    public void Stretch() => _isStretched = true;

    /// <summary>Back to the production waits, also for a worker that is in a long one.</summary>
    public void Restore()
    {
        _isStretched = false;
        _wake.Signal();
    }

    public void Signal() => _wake.Signal();

    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        var isLong = _isStretched;

        _sleepsLong = isLong;

        try
        {
            return await _wake.WaitAsync(isLong ? Stretched : timeout, ct);
        }
        finally
        {
            _sleepsLong = false;
        }
    }
}
