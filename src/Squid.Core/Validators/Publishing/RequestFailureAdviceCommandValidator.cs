using FluentValidation;
using Squid.Message.Commands.Publishing;

namespace Squid.Core.Validators.Publishing;

public class RequestFailureAdviceCommandValidator : FluentMessageValidator<RequestFailureAdviceCommand>
{
    public RequestFailureAdviceCommandValidator()
    {
        RuleFor(c => c.TextSha256).NotEmpty().WithMessage("Say which text you read, by its SHA-256.");
        RuleFor(c => c.Provider).NotEmpty().WithMessage("Say which provider the text may be sent to.");
        RuleFor(c => c.Model).NotEmpty().WithMessage("Say which model the text may be sent to.");
    }
}
