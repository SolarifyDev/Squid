using System.Collections.Concurrent;
using System.Threading;
using Squid.Core.Services.Caching;

namespace Squid.IntegrationTests.Services.Account;

/// <summary>An in-memory <see cref="ICacheManager"/> standing in for Redis that records every eviction.</summary>
internal sealed class RecordingCacheManager : ICacheManager
{
    private readonly ConcurrentDictionary<string, object> _entries = new();

    public ConcurrentBag<string> Removed { get; private set; } = new();

    public void Reset()
    {
        _entries.Clear();
        Removed = new ConcurrentBag<string>();
    }

    public bool Contains(string key) => _entries.ContainsKey(key);

    public Task<T> GetAsync<T>(string key, ICachingSetting setting, CancellationToken cancellationToken) where T : class => Task.FromResult(_entries.TryGetValue(key, out var value) ? (T)value : null);

    public Task<T> UsingCacheAsync<T>(string key, ICachingSetting setting, Func<string, Task<T>> whenNotFound, CancellationToken cancellationToken = default) where T : class => GetOrAddAsync(key, whenNotFound, setting, cancellationToken);

    public async Task<T> GetOrAddAsync<T>(string key, Func<string, Task<T>> whenNotFound, ICachingSetting setting, CancellationToken cancellationToken = default) where T : class
    {
        if (_entries.TryGetValue(key, out var cached)) return (T)cached;

        var result = await whenNotFound(key);

        if (result != null) _entries[key] = result;

        return result;
    }

    public Task<T> GetOrAddAsync<T>(string key, Func<Task<T>> whenNotFound, ICachingSetting setting, CancellationToken cancellationToken = default) where T : class => GetOrAddAsync(key, _ => whenNotFound(), setting, cancellationToken);

    public Task SetAsync(string key, object data, ICachingSetting setting, CancellationToken cancellationToken = default)
    {
        if (data != null) _entries[key] = data;

        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key, ICachingSetting setting, CancellationToken cancellationToken = default)
    {
        _entries.TryRemove(key, out _);
        Removed.Add(key);

        return Task.CompletedTask;
    }
}
