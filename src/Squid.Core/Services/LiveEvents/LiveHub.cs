using System.Runtime.CompilerServices;
using Squid.Core.Settings.LiveEvents;
using Squid.Message.Models.LiveEvents;

namespace Squid.Core.Services.LiveEvents;

/// <summary>Follows pieces of long work for any number of readers. It does not check who may read: whoever opens a stream to a person does.</summary>
public interface ILiveHub
{
    /// <summary>
    /// First the work as it is (<see cref="LiveEventNames.Snapshot"/>), then every change, last its end; without a last event when there is no such work, or none any more. <paramref name="after"/> is the number of the last line
    /// the reader has: it then gets what came after it, once and in order, from whichever server it asks. <paramref name="tail"/> is the most lines a snapshot may bring; a reader further behind than that starts over with the
    /// last ones, and one without it gets every line.
    /// </summary>
    IAsyncEnumerable<LiveEvent> FollowAsync(LiveTopic topic, long? after, int? tail, CancellationToken ct);
}

public sealed class LiveHub(ILifetimeScope services, ILiveWatcher watcher, LiveEventSetting setting) : ILiveHub, ISingletonDependency, IDisposable
{
    private readonly Dictionary<LiveTopic, LiveFeed> _feeds = [];

    /// <summary>What somebody on this server follows.</summary>
    internal IReadOnlyCollection<LiveTopic> Followed
    {
        get { lock (_feeds) return _feeds.Keys.ToList(); }
    }

    public async IAsyncEnumerable<LiveEvent> FollowAsync(LiveTopic topic, long? after, int? tail, [EnumeratorCancellation] CancellationToken ct)
    {
        var feed = Join(topic);
        var isOver = false;

        try
        {
            // Once round for a reader who keeps up; again, from where it is, each time it falls too far behind.
            while (!isOver && await feed.IsReadyForAsync(after, ct).ConfigureAwait(false))
            {
                await foreach (var ev in ForgottenLinesAsync(topic, feed, after, tail, ct).ConfigureAwait(false))
                {
                    after = ev.Cursor;

                    yield return ev;
                }

                await foreach (var ev in ChangesAsync(feed, after, tail, ct).ConfigureAwait(false))
                {
                    after = ev.Cursor ?? 0;
                    isOver = ev.Name == LiveEventNames.Finished;

                    yield return ev;
                }
            }
        }
        finally
        {
            Leave(topic, feed);
        }
    }

    // For a reader who wants every line but is behind those remembered: from the database, by the page and as fast as it takes them.
    private async IAsyncEnumerable<LiveEvent> ForgottenLinesAsync(LiveTopic topic, LiveFeed feed, long? after, int? tail, [EnumeratorCancellation] CancellationToken ct)
    {
        if (tail != null || after is not { } cursor || !feed.HasForgottenLinesAfter(cursor)) yield break;

        yield return feed.SnapshotWithoutLines(cursor);

        while (feed.HasForgottenLinesAfter(cursor))
        {
            var reading = await ReadAsync(topic, cursor, ct).ConfigureAwait(false);

            if (reading is not { Lines.Count: > 0 }) yield break;

            cursor = reading.Lines[^1].Sequence;

            yield return LiveMemory.Page(reading.Lines);
        }
    }

    private static async IAsyncEnumerable<LiveEvent> ChangesAsync(LiveFeed feed, long? after, int? tail, [EnumeratorCancellation] CancellationToken ct)
    {
        var viewer = feed.Attach(after, tail);

        try
        {
            await foreach (var ev in viewer.TakeAsync(ct).ConfigureAwait(false)) yield return ev;
        }
        finally
        {
            feed.Detach(viewer);
        }
    }

    private LiveFeed Join(LiveTopic topic)
    {
        lock (_feeds)
        {
            if (!_feeds.TryGetValue(topic, out var feed))
            {
                _feeds[topic] = feed = new LiveFeed(topic, (after, ct) => ReadAsync(topic, after, ct), watcher, setting);
                feed.Start();
            }

            feed.Followers++;

            return feed;
        }
    }

    private void Leave(LiveTopic topic, LiveFeed feed)
    {
        lock (_feeds)
        {
            if (--feed.Followers > 0) return;

            _feeds.Remove(topic);
        }

        feed.Stop();
    }

    private async Task<LiveReading> ReadAsync(LiveTopic topic, long? after, CancellationToken ct)
    {
        await using var scope = services.BeginLifetimeScope();

        var source = scope.Resolve<IEnumerable<ILiveSource>>().Single(source => source.Kind == topic.Kind);

        return await source.ReadAsync(topic.Id, after, setting.LineLimit, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_feeds)
        {
            foreach (var feed in _feeds.Values) feed.Stop();
        }
    }
}
