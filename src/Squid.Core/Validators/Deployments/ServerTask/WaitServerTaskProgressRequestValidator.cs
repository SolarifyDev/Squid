using FluentValidation;
using Squid.Message.Requests.Deployments.ServerTask;

namespace Squid.Core.Validators.Deployments.ServerTask;

public class WaitServerTaskProgressRequestValidator : FluentMessageValidator<WaitServerTaskProgressRequest>
{
    public WaitServerTaskProgressRequestValidator()
    {
        RuleFor(r => r.WaitSeconds).InclusiveBetween(WaitServerTaskProgressRequest.MinWaitSeconds, WaitServerTaskProgressRequest.MaxWaitSeconds);
        RuleFor(r => r.Take).InclusiveBetween(1, WaitServerTaskProgressRequest.MaxTake).When(r => r.Take.HasValue);
    }
}
