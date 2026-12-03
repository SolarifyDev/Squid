using FluentValidation;
using Squid.Message.Commands.Plans;

namespace Squid.Core.Validators.Plans;

/// <summary>
/// The shape of an apply: operations and a token, and a confirmation method (at most <see cref="ApplyPlanCommand.MaxConfirmationMethodLength"/>
/// characters) whenever a plan is confirmed. The operations themselves need no rules here: the token holds a hash of the previewed request, so
/// anything but the request the preview validated is refused as a mismatch.
/// </summary>
public class ApplyPlanCommandValidator : FluentMessageValidator<ApplyPlanCommand>
{
    public ApplyPlanCommandValidator()
    {
        RuleFor(c => c.Operations).NotEmpty();
        RuleFor(c => c.Token).NotEmpty();
        RuleFor(c => c.ConfirmationMethod).MaximumLength(ApplyPlanCommand.MaxConfirmationMethodLength);
        RuleFor(c => c.ConfirmationMethod).NotEmpty().When(c => !string.IsNullOrEmpty(c.ConfirmedPlanId)).WithMessage("Say how the plan was confirmed (for example harness-prompt, elicitation or resend)");
    }
}
