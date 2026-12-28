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
        RuleFor(c => c.PackageSha256).Matches("^[0-9a-fA-F]{64}$").When(c => c.PackageSha256 != null).WithMessage("The SHA-256 has to be 64 hexadecimal digits.");
        ConfirmedPublicNamesRules.Add(this, c => c.ConfirmedPublicNames, c => c.PackageSha256);
        StepsAnswerRules.Add(this, c => c.Steps, c => c.StepsSha256);
    }
}
