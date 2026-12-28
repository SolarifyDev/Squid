using Squid.Api.LiveEvents.Exceptions;
using Squid.Core.Settings.LiveEvents;

namespace Squid.Api.LiveEvents;

/// <summary>How many streams each person has open on this server. Every open stream costs memory and a connection, so one account may not take them all.</summary>
public sealed class LiveStreamPlaces(LiveEventSetting setting)
{
    private readonly Dictionary<int, int> _taken = [];

    /// <summary>Takes one of the person's places until disposed; throws <see cref="LiveStreamLimitReachedException"/> when none is left.</summary>
    public IDisposable Take(int userId)
    {
        lock (_taken)
        {
            var taken = _taken.GetValueOrDefault(userId);

            if (taken >= setting.StreamLimit)
                throw new LiveStreamLimitReachedException(setting.StreamLimit);

            _taken[userId] = taken + 1;
        }

        return new Place(this, userId);
    }

    private void GiveBack(int userId)
    {
        lock (_taken)
        {
            if (--_taken[userId] == 0) _taken.Remove(userId);
        }
    }

    private sealed class Place(LiveStreamPlaces places, int userId) : IDisposable
    {
        private int _isGivenBack;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _isGivenBack, 1) == 0) places.GiveBack(userId);
        }
    }
}
