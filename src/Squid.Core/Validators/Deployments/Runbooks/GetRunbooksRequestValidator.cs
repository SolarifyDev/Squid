using FluentValidation;
using Squid.Message.Requests.Deployments.Runbook;

namespace Squid.Core.Validators.Deployments.Runbooks;

public class GetRunbooksRequestValidator : FluentMessageValidator<GetRunbooksRequest>
{
    public GetRunbooksRequestValidator()
    {
        RuleFor(request => request.ProjectId).GreaterThan(0);
        RuleFor(request => request.SpaceId).GreaterThan(0)
            .When(request => request.SpaceId.HasValue);
    }
}
