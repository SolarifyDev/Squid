using FluentValidation;
using Squid.Message.Requests.Deployments.Runbook;

namespace Squid.Core.Validators.Deployments.Runbooks;

public class GetRunbookRunRequestValidator : FluentMessageValidator<GetRunbookRunRequest>
{
    public GetRunbookRunRequestValidator()
    {
        RuleFor(request => request.RunId).GreaterThan(0);
        RuleFor(request => request.SpaceId).GreaterThan(0)
            .When(request => request.SpaceId.HasValue);
    }
}
