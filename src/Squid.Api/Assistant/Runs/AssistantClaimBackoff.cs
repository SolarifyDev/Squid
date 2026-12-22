namespace Squid.Api.Assistant.Runs;

/// <summary>How long an idle worker waits before it looks for a run again: <see cref="AssistantRunTimings.ClaimPoll"/> after the first empty claim, doubling with each further one up to <see cref="AssistantRunTimings.ClaimPollMax"/>, and back to the start once a claim finds a run.</summary>
public sealed class AssistantClaimBackoff
{
    private TimeSpan _next = AssistantRunTimings.ClaimPoll;

    /// <summary>A claim found nothing: how long to wait now.</summary>
    public TimeSpan OnEmpty()
    {
        var wait = _next;

        _next = TimeSpan.FromTicks(Math.Min(_next.Ticks * 2, AssistantRunTimings.ClaimPollMax.Ticks));

        return wait;
    }

    public void OnFound() => _next = AssistantRunTimings.ClaimPoll;
}
