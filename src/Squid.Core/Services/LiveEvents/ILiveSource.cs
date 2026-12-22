namespace Squid.Core.Services.LiveEvents;

/// <summary>One kind of long work that can be followed live. A source only reads; who follows, what changed and how far each reader is are the same for every kind of work (<see cref="ILiveHub"/>).</summary>
public interface ILiveSource : IScopedDependency
{
    string Kind { get; }

    /// <summary>
    /// The work as it is now, with at most <paramref name="take"/> of its lines after <paramref name="after"/>, oldest first; without <paramref name="after"/>, its last <paramref name="take"/> lines. Null when there is no such
    /// work. The state is read before the lines, so a reading that says the work is finished has the lines written before its end.
    /// </summary>
    Task<LiveReading> ReadAsync(string id, long? after, int take, CancellationToken ct);
}

/// <param name="State">The work's own state, one object.</param>
/// <param name="Items">What the work consists of besides its lines, each in its part of an event ("steps", "outputs").</param>
/// <param name="Finished">Nothing more will be written.</param>
public sealed record LiveReading(object State, IReadOnlyList<LiveItem> Items, IReadOnlyList<LiveLine> Lines, bool Finished);

public sealed record LiveItem(string Part, long Id, object Value);

public sealed record LiveLine(long Sequence, long Id, object Value);
