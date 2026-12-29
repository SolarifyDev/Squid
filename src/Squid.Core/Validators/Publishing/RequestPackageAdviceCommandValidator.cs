using FluentValidation;
using Squid.Message.Commands.Publishing;

namespace Squid.Core.Validators.Publishing;

public class RequestPackageAdviceCommandValidator : FluentMessageValidator<RequestPackageAdviceCommand>
{
    public RequestPackageAdviceCommandValidator()
    {
        RuleFor(c => c.PackageId).NotEmpty().WithMessage("Say which package to ask about.");
        RuleFor(c => c.Version).NotEmpty().WithMessage("Say which version to ask about.");
        RuleFor(c => c.PackageSha256).NotEmpty().WithMessage("Say which file of the version to ask about, by its SHA-256.");
        RuleFor(c => c.Provider).NotEmpty().WithMessage("Say which provider the files may be sent to.");
        RuleFor(c => c.Model).NotEmpty().WithMessage("Say which model the files may be sent to.");
    }
}
