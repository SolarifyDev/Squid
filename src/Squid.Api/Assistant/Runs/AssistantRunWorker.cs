using System.Collections.Concurrent;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant.Runs;

/// <summary>
/// Runs on every replica: while the assistant is on, claims queued runs (and runs a dead replica left, once their lease ran out) while fewer than the settings' max concurrent runs run on this replica, and runs each
/// in a scope of its own. The claim is the database's (<see cref="IAssistantRunStore.TryClaimAsync"/>), so replicas need no other coordination. A run that fails is ended by its own pipeline; this loop only survives the database
/// being away.
/// </summary>
public sealed class AssistantRunWorker : BackgroundService
{
    private static readonly string WorkerId = $"{Environment.MachineName}:{Guid.NewGuid():N}";

    private readonly ILifetimeScope _root;
    private readonly ConcurrentDictionary<Task, byte> _running = new();
    private readonly AssistantClaimBackoff _backoff = new();
    private readonly AssistantWorkerSettingsCache _settings;

    public AssistantRunWorker(ILifetimeScope root)
    {
        _root = root;
        _settings = new AssistantWorkerSettingsCache(ct => LoadSettingsAsync(_root, ct), () => DateTime.UtcNow);
    }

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
            var wait = await NextWaitAsync(stoppingToken).ConfigureAwait(false);

            if (wait > TimeSpan.Zero) await Task.Delay(wait, stoppingToken).ConfigureAwait(false);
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

    // How long to wait before the next step. With the assistant off nothing is claimed and nothing is read until the settings are due again; a run that was found starts over at once.
    private async Task<TimeSpan> NextWaitAsync(CancellationToken stoppingToken)
    {
        var settings = await _settings.GetAsync(stoppingToken).ConfigureAwait(false);

        if (!settings.Enabled) return AssistantRunTimings.SettingsCacheTtl;

        if (_running.Count >= settings.MaxConcurrent) return AssistantRunTimings.ClaimPoll;

        if (await TryStartAsync(stoppingToken).ConfigureAwait(false))
        {
            _backoff.OnFound();

            return TimeSpan.Zero;
        }

        return _backoff.OnEmpty();
    }

    private async Task<bool> TryStartAsync(CancellationToken stoppingToken)
    {
        var claimed = await ClaimAsync(stoppingToken).ConfigureAwait(false);

        if (claimed == null) return false;

        var task = Task.Run(() => RunOneAsync(claimed, stoppingToken), CancellationToken.None);

        _running[task] = 0;

        _ = task.ContinueWith(t => _running.TryRemove(t, out _), TaskScheduler.Default);

        return true;
    }

    /// <summary>Reads what the worker needs through the status reader: the settings row's key is never decrypted by a poll.</summary>
    public static async Task<AssistantWorkerSettings> LoadSettingsAsync(ILifetimeScope root, CancellationToken ct)
    {
        await using var scope = root.BeginLifetimeScope();

        return AssistantWorkerSettingsCache.From(await scope.Resolve<IAssistantModelStatusReader>().GetAsync(ct).ConfigureAwait(false));
    }

    private Task<ClaimedRun> ClaimAsync(CancellationToken ct) => _root.Resolve<IAssistantRunStore>().TryClaimAsync(WorkerId, AssistantRunTimings.Lease, ct);

    private async Task RunOneAsync(ClaimedRun claimed, CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = _root.BeginLifetimeScope();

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
        services.AddScoped<IAssistantRunGate, AssistantRunGate>();
        services.AddScoped<AssistantRunExecution>();

        return services.AddHostedService<AssistantRunWorker>();
    }
}
