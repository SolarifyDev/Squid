using FluentValidation;
using Squid.Core.Services.Plans;
using Squid.Core.Validators.Publishing;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Validators.Apps;

public class PublishAppCommandValidator : FluentMessageValidator<PublishAppCommand>
{
    public const int MaxNameLength = 200;

    public PublishAppCommandValidator()
    {
        RuleFor(c => c.PackageId).NotEmpty().WithMessage("Say which package to publish.");
        RuleFor(c => c.Version).NotEmpty().WithMessage("Say which version to publish.");
        RuleFor(c => c.Name).MaximumLength(MaxNameLength).Must(name => !PersonText.HasHiddenCharacters(name)).WithMessage($"The app name {PublishPackageCommandValidator.HiddenCharactersMessage}.");
        RuleFor(c => c.ContainerPort).InclusiveBetween(1, 65535).When(c => c.ContainerPort != null).WithMessage("The port has to be between 1 and 65535.");
    }
}
