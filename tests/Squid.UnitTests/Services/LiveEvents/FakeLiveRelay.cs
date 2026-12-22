using System.Linq;
using Squid.Core.Services.LiveEvents;

namespace Squid.UnitTests.Services.LiveEvents;

/// <summary>A relay in memory: servers that share a <see cref="Channel"/> hear each other's changes, never their own, as over Redis.</summary>
internal sealed class FakeLiveRelay(FakeLiveRelay.Channel channel = null) : ILiveRelay
{
    private readonly Channel _channel = channel ?? new Channel();

    public bool Broken { get; set; }

    public int Listeners { get; private set; }

    public void Listen(Action<LiveTopic> changedElsewhere)
    {
        Listeners++;
        _channel.Join(this, changedElsewhere);
    }

    public void Send(LiveTopic topic)
    {
        if (Broken) throw new InvalidOperationException("the relay is broken");

        _channel.Send(this, topic);
    }

    internal sealed class Channel
    {
        private readonly object _gate = new();
        private readonly List<(FakeLiveRelay Server, Action<LiveTopic> Hears)> _servers = [];
        private readonly List<LiveTopic> _sent = [];

        /// <summary>While true nothing arrives, as while Redis is down.</summary>
        public bool Down { get; set; }

        public IReadOnlyList<LiveTopic> Sent
        {
            get { lock (_gate) return _sent.ToList(); }
        }

        public void Join(FakeLiveRelay server, Action<LiveTopic> hears)
        {
            lock (_gate) _servers.Add((server, hears));
        }

        public void Send(FakeLiveRelay from, LiveTopic topic)
        {
            List<Action<LiveTopic>> others;

            lock (_gate)
            {
                _sent.Add(topic);
                others = Down ? [] : _servers.Where(s => s.Server != from).Select(s => s.Hears).ToList();
            }

            foreach (var hears in others) hears(topic);
        }
    }
}
