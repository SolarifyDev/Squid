using FluentValidation;
using Squid.Message.Commands.Deployments.Runbook;

namespace Squid.Core.Validators.Deployments.Runbooks;

public class CancelRunbookRunCommandValidator : FluentMessageValidator<CancelRunbookRunCommand>
{
    public CancelRunbookRunCommandValidator()
    {
        RuleFor(command => command.RunId).GreaterThan(0);
        RuleFor(command => command.SpaceId).GreaterThan(0)
            .When(command => command.SpaceId.HasValue);
    }
}
