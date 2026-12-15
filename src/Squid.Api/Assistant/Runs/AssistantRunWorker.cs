using System.Collections.Concurrent;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant.Runs;

/// <summary>
/// Runs on every replica: claims queued runs (and runs a dead replica left, once their lease ran out) while fewer than the settings' <see cref="AssistantModelLimits.MaxConcurrentConversations"/> run on this replica, and runs each
/// in a scope of its own. The claim is the database's (<see cref="IAssistantRunStore.TryClaimAsync"/>), so replicas need no other coordination. A run that fails is ended by its own pipeline; this loop only survives the database
/// being away.
/// </summary>
public sealed class AssistantRunWorker(ILifetimeScope root) : BackgroundService
{
    private static readonly string WorkerId = $"{Environment.MachineName}:{Guid.NewGuid():N}";

    private readonly ConcurrentDictionary<Task, byte> _running = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await StepAsync(stoppingToken).ConfigureAwait(false);
        }

        await Task.WhenAll(_running.Keys).ConfigureAwait(false);
    }

    private async Task StepAsync(CancellationToken stoppingToken)
    {
        try
        {
            var claimed = await TryStartAsync(stoppingToken).ConfigureAwait(false);

            if (!claimed) await Task.Delay(AssistantRunTimings.ClaimPoll, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "The assistant run worker could not look for a run; trying again");

            await DelayQuietlyAsync(AssistantRunTimings.ErrorBackoff, stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> TryStartAsync(CancellationToken stoppingToken)
    {
        if (_running.Count >= await MaxConcurrentAsync(stoppingToken).ConfigureAwait(false)) return false;

        var claimed = await ClaimAsync(stoppingToken).ConfigureAwait(false);

        if (claimed == null) return false;

        var task = Task.Run(() => RunOneAsync(claimed, stoppingToken), CancellationToken.None);

        _running[task] = 0;

        _ = task.ContinueWith(t => _running.TryRemove(t, out _), TaskScheduler.Default);

        return true;
    }

    private async Task<int> MaxConcurrentAsync(CancellationToken ct)
    {
        await using var scope = root.BeginLifetimeScope();

        var settings = await scope.Resolve<IAssistantModelDataProvider>().GetAsync(ct).ConfigureAwait(false);

        return Math.Max(1, settings?.MaxConcurrentConversations ?? AssistantModelLimits.DefaultMaxConcurrentConversations);
    }

    private Task<ClaimedRun> ClaimAsync(CancellationToken ct) => root.Resolve<IAssistantRunStore>().TryClaimAsync(WorkerId, AssistantRunTimings.Lease, ct);

    private async Task RunOneAsync(ClaimedRun claimed, CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = root.BeginLifetimeScope();

            await scope.Resolve<AssistantRunExecution>().RunAsync(claimed, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Assistant run {RunId} stopped unexpectedly", claimed.RunId);
        }
    }

    private static async Task DelayQuietlyAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }
}

public static class AssistantRunRegistration
{
    public static IServiceCollection AddSquidAssistantRuns(this IServiceCollection services)
    {
        services.AddScoped<AssistantRunExecution>();

        return services.AddHostedService<AssistantRunWorker>();
    }
}
