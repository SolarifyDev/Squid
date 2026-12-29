using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Squid.E2ETests.Routing;

/// <summary>
/// Counts the SQL commands EF Core sends to one database while it is alive, from the <c>Microsoft.EntityFrameworkCore</c> diagnostic events
/// the hosted API emits — the HTTP-level twin of the integration tier's command interceptor. Only commands on the given database
/// count, so test classes running in parallel against their own databases do not interfere.
/// </summary>
public sealed class SqlCommandCounter : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object>>, IDisposable
{
    private readonly string _database;
    private readonly IDisposable _allListeners;
    private readonly List<IDisposable> _subscriptions = [];
    private int _count;

    public SqlCommandCounter(string database)
    {
        _database = database;
        _allListeners = DiagnosticListener.AllListeners.Subscribe(this);
    }

    public int Count => Volatile.Read(ref _count);

    public void OnNext(DiagnosticListener listener)
    {
        if (listener.Name != DbLoggerCategory.Name) return;

        lock (_subscriptions) _subscriptions.Add(listener.Subscribe(this));
    }

    public void OnNext(KeyValuePair<string, object> value)
    {
        if (value.Key != RelationalEventId.CommandExecuting.Name || value.Value is not CommandEventData data || data.Command.Connection?.Database != _database || !IsPartOfARequest()) return;

        Interlocked.Increment(ref _count);
    }

    // The host also reads on its own from time to time (the assistant's worker its settings, the polling listener the agents it trusts), and such a read can fall into the count.
    private static bool IsPartOfARequest()
    {
        for (var activity = Activity.Current; activity != null; activity = activity.Parent)
            if (activity.OperationName == "Microsoft.AspNetCore.Hosting.HttpRequestIn") return true;

        return false;
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void Dispose()
    {
        _allListeners.Dispose();

        lock (_subscriptions) _subscriptions.ForEach(s => s.Dispose());
    }
}
