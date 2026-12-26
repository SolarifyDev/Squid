using FluentValidation;
using Squid.Message.Requests.Deployments.Runbook;

namespace Squid.Core.Validators.Deployments.Runbooks;

public class GetRunbookRunLogsRequestValidator : FluentMessageValidator<GetRunbookRunLogsRequest>
{
    public GetRunbookRunLogsRequestValidator()
    {
        RuleFor(request => request.RunId).GreaterThan(0);
        RuleFor(request => request.SpaceId).GreaterThan(0)
            .When(request => request.SpaceId.HasValue);
        RuleFor(request => request.AfterSequenceNumber).GreaterThanOrEqualTo(0)
            .When(request => request.AfterSequenceNumber.HasValue);
        RuleFor(request => request.Take).GreaterThan(0)
            .When(request => request.Take.HasValue);
    }
}
