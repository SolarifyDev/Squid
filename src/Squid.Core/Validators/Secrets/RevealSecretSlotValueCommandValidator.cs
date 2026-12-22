using FluentValidation;
using Squid.Message.Commands.Secrets;

namespace Squid.Core.Validators.Secrets;

public class RevealSecretSlotValueCommandValidator : FluentMessageValidator<RevealSecretSlotValueCommand>
{
    public RevealSecretSlotValueCommandValidator()
    {
        RuleFor(c => c.SlotId).NotEmpty().MaximumLength(64);
    }
}
