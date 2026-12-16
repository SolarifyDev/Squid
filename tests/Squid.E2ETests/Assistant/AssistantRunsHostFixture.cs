using Microsoft.Extensions.DependencyInjection;
using Squid.Api.Assistant.Runs;
using Squid.E2ETests.Infrastructure;

namespace Squid.E2ETests.Assistant;

/// <summary>The API host of the assistant's run tests with the wait between two tries of a model call replaced by one a test controls: short by default, so a run that is retried five times does not take half a minute, and long when a test needs the run to sit in its backoff.</summary>
public class AssistantRunsHostFixture<TTestClass> : ApiHostE2EFixture<TTestClass>
{
    public RecordingRetryPacing Pacing { get; } = new();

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
