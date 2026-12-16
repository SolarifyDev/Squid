using System.Collections.Concurrent;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant.Runs;

/// <summary>
/// Runs on every replica: while the assistant is on, claims queued runs (and runs a dead replica left, once their lease ran out) while fewer than the settings' max concurrent runs run on this replica, and runs each
/// in a scope of its own, and looks again at once when a message is sent or an approval decided on this replica (<see cref="IAssistantRunWake"/>). The claim is the database's (<see cref="IAssistantRunStore.TryClaimAsync"/>), so replicas need no other coordination. A run that fails is ended by its own pipeline; this loop only survives the database
/// being away.
/// </summary>
public sealed class AssistantRunWorker : BackgroundService
{
    private static readonly string WorkerId = $"{Environment.MachineName}:{Guid.NewGuid():N}";

    private readonly ILifetimeScope _root;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly IAssistantRunWake _wake;
    private readonly ConcurrentDictionary<Task, byte> _running = new();
    private readonly AssistantClaimBackoff _backoff = new();
    private readonly AssistantWorkerSettingsCache _settings;
    private DateTime _lastOfflineSweep = DateTime.MinValue;

    public AssistantRunWorker(ILifetimeScope root, IHostApplicationLifetime lifetime, IAssistantRunWake wake)
    {
        _root = root;
        _lifetime = lifetime;
        _wake = wake;
        _settings = new AssistantWorkerSettingsCache(ct => LoadSettingsAsync(_root, ct), () => DateTime.UtcNow);
    }

    // The host waits for open responses (an event stream a browser keeps open) before it tells background services to stop, so the worker listens to ApplicationStopping too: its runs are handed over at once, not after that wait.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _lifetime.ApplicationStopping);

        while (!stopping.IsCancellationRequested)
        {
            await StepAsync(stopping.Token).ConfigureAwait(false);
        }

        await Task.WhenAll(_running.Keys).ConfigureAwait(false);
    }

    // stoppingToken here is the linked one of ExecuteAsync (the host's stop and ApplicationStopping), so an idle worker's wait ends at once too.
    private async Task StepAsync(CancellationToken stoppingToken)
    {
        try
        {
            var wait = await NextWaitAsync(stoppingToken).ConfigureAwait(false);

            if (wait > TimeSpan.Zero && await _wake.WaitAsync(wait, stoppingToken).ConfigureAwait(false)) _backoff.OnFound();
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

    // How long to wait before the next step. With the built-in assistant off and no computer paired nothing is claimed and nothing is read until the settings are due again; a run that was found starts over at once.
    private async Task<TimeSpan> NextWaitAsync(CancellationToken stoppingToken)
    {
        var settings = await _settings.GetAsync(stoppingToken).ConfigureAwait(false);

        if (!settings.Enabled && !settings.LocalEngines) return AssistantRunTimings.SettingsCacheTtl;

        await FailOfflineRunsIfDueAsync(settings, stoppingToken).ConfigureAwait(false);

        if (_running.Count >= settings.MaxConcurrent) return AssistantRunTimings.ClaimPoll;

        if (await TryStartAsync(settings, stoppingToken).ConfigureAwait(false))
        {
            _backoff.OnFound();

            return TimeSpan.Zero;
        }

        return _backoff.OnEmpty();
    }

    // Runs queued for a computer that is not online end after a while: looked for every so often, and only while a computer is paired.
    private async Task FailOfflineRunsIfDueAsync(AssistantWorkerSettings settings, CancellationToken stoppingToken)
    {
        if (!settings.LocalEngines || DateTime.UtcNow - _lastOfflineSweep < AssistantRunnerLimits.OfflineSweepInterval) return;

        _lastOfflineSweep = DateTime.UtcNow;

        var ended = await _root.Resolve<IAssistantLocalRunStore>().FailOfflineAsync(stoppingToken).ConfigureAwait(false);

        if (ended > 0) Log.Warning("{Count} assistant run(s) failed because their computer was not online", ended);
    }

    private async Task<bool> TryStartAsync(AssistantWorkerSettings settings, CancellationToken stoppingToken)
    {
        var claimed = await ClaimAsync(settings.Enabled, stoppingToken).ConfigureAwait(false);

        if (claimed == null) return false;

        var task = Task.Run(() => RunOneAsync(claimed, stoppingToken), CancellationToken.None);

        _running[task] = 0;

        _ = task.ContinueWith(t => FreeSlot(t), TaskScheduler.Default);

        return true;
    }

    // A run that ended frees a place: when runs were waiting for one, the worker looks again now.
    private void FreeSlot(Task finished)
    {
        _running.TryRemove(finished, out _);

        _wake.Signal();
    }

    /// <summary>Reads what the worker needs through the status reader: the settings row's key is never decrypted by a poll.</summary>
    public static async Task<AssistantWorkerSettings> LoadSettingsAsync(ILifetimeScope root, CancellationToken ct)
    {
        await using var scope = root.BeginLifetimeScope();

        var status = await scope.Resolve<IAssistantModelStatusReader>().GetAsync(ct).ConfigureAwait(false);
        var paired = status.Limits.AllowLocalEngines && await root.Resolve<IAssistantRunnerStore>().AnyActiveAsync(ct).ConfigureAwait(false);

        return AssistantWorkerSettingsCache.From(status, paired);
    }

    private Task<ClaimedRun> ClaimAsync(bool includeBuiltin, CancellationToken ct) => _root.Resolve<IAssistantRunStore>().TryClaimAsync(WorkerId, AssistantRunTimings.Lease, includeBuiltin, ct);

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
        services.AddSingleton<IAssistantRetryPacing, AssistantRetryPacing>();

        return services.AddHostedService<AssistantRunWorker>();
    }
}
