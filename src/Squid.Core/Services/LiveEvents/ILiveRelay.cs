namespace Squid.Core.Services.LiveEvents;

/// <summary>
/// Tells the other servers of this installation that a piece of work changed, so a reader connected to one server sees what another does. It only wakes them: what changed is read from the database. A message that is lost is
/// made up for by <see cref="Settings.LiveEvents.LiveEventSetting.FallbackReadMilliseconds"/>, so no caller learns of a failure.
/// </summary>
public interface ILiveRelay : ISingletonDependency
{
    /// <summary>Returns at once.</summary>
    void Send(LiveTopic topic);

    /// <summary>Calls <paramref name="changedElsewhere"/> for each change another server sends, never for one of this server's own.</summary>
    void Listen(Action<LiveTopic> changedElsewhere);
}
