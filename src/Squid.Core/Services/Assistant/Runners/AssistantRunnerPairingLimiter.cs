namespace Squid.Core.Services.Assistant.Runners;

/// <summary>
/// Limits how many wrong pairing codes are tried: per address and overall, in a sliding window. Kept in memory on each replica (the code space is 31^8 and a code lives ten minutes, so even every replica's allowance together is hopeless
/// for a guesser). Only wrong codes count, so an honest person who mistypes once is never in its way, and a right code never counts.
/// </summary>
public interface IAssistantRunnerPairingLimiter : ISingletonDependency
{
    /// <summary>Throws <c>RunnerPairingRateLimitedException</c> when <paramref name="address"/> (or everyone together) has failed too often recently.</summary>
    void EnsureAllowed(string address);

    void RecordFailure(string address);
}

public sealed class AssistantRunnerPairingLimiter(TimeProvider time = null) : IAssistantRunnerPairingLimiter
{
    private readonly object _gate = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, Queue<DateTimeOffset>> _byAddress = new();
    private readonly Queue<DateTimeOffset> _overall = new();

    public void EnsureAllowed(string address)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();

            Trim(_overall, now);

            if (_overall.Count >= AssistantRunnerLimits.PairingFailuresOverall || (_byAddress.TryGetValue(Key(address), out var own) && Trim(own, now) >= AssistantRunnerLimits.PairingFailuresPerAddress))
                throw new Exceptions.RunnerPairingRateLimitedException();
        }
    }

    public void RecordFailure(string address)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();

            _overall.Enqueue(now);

            if (!_byAddress.TryGetValue(Key(address), out var own)) _byAddress[Key(address)] = own = new Queue<DateTimeOffset>();

            own.Enqueue(now);

            ForgetQuietAddresses(now);
        }
    }

    private void ForgetQuietAddresses(DateTimeOffset now)
    {
        foreach (var address in _byAddress.Where(a => Trim(a.Value, now) == 0).Select(a => a.Key).ToList()) _byAddress.Remove(address);
    }

    private static int Trim(Queue<DateTimeOffset> failures, DateTimeOffset now)
    {
        while (failures.Count > 0 && now - failures.Peek() > AssistantRunnerLimits.PairingWindow) failures.Dequeue();

        return failures.Count;
    }

    private static string Key(string address) => address ?? string.Empty;
}
