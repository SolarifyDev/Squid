using FluentValidation;
using Squid.Message.Requests.Deployments.Interruption;
using Squid.Message.Requests.Deployments.Release;
using Squid.Message.Requests.Events;

namespace Squid.Core.Validators.Deployments;

/// <summary>A canonical release, interruption or event list is always about one space: without one it is refused, never widened to all spaces.</summary>
public class ListReleasesRequestValidator : FluentMessageValidator<ListReleasesRequest>
{
    public ListReleasesRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class ListTaskInterruptionsRequestValidator : FluentMessageValidator<ListTaskInterruptionsRequest>
{
    public ListTaskInterruptionsRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class ListEventsRequestValidator : FluentMessageValidator<ListEventsRequest>
{
    public ListEventsRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}
