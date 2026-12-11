namespace Squid.Core.Services.Plans;

/// <summary>
/// The message instances of the current scope that are sent for a dry run: they go through every step of the pipe and stop right before
/// their handler. Marked by reference, so only the very instance marked stops; another message of the same type, or one its handler sends, runs.
/// </summary>
public interface IDryRunScope : IScopedDependency
{
    void Mark(object message);

    void Unmark(object message);

    bool IsMarked(object message);
}

public sealed class DryRunScope : IDryRunScope
{
    private readonly HashSet<object> _marked = new(ReferenceEqualityComparer.Instance);

    public void Mark(object message)
    {
        lock (_marked) _marked.Add(message);
    }

    public void Unmark(object message)
    {
        lock (_marked) _marked.Remove(message);
    }

    public bool IsMarked(object message)
    {
        if (message == null) return false;

        lock (_marked) return _marked.Contains(message);
    }
}
