using FluentValidation;
using Squid.Message.Commands.Secrets;

namespace Squid.Core.Validators.Secrets;

public class SaveSecretSlotValueCommandValidator : FluentMessageValidator<SaveSecretSlotValueCommand>
{
    public SaveSecretSlotValueCommandValidator()
    {
        RuleFor(c => c.SlotId).NotEmpty().MaximumLength(64);
        RuleFor(c => c.Value).NotEmpty().MaximumLength(SaveSecretSlotValueCommand.MaxValueLength);
    }
}
