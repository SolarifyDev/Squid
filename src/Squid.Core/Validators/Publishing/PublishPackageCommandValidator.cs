using FluentValidation;
using Squid.Core.Services.Plans;
using Squid.Message.Commands.Publishing;

namespace Squid.Core.Validators.Publishing;

/// <summary>
/// The names a publish writes and shows a person who confirms it (the project name, the roles) never hold control or format characters: a line break or a
/// bidirectional override in one could make the confirmation read as something else.
/// </summary>
public class PublishPackageCommandValidator : FluentMessageValidator<PublishPackageCommand>
{
    public const string HiddenCharactersMessage = "must not contain control or format characters (line breaks, tabs, bidirectional overrides, zero-width characters)";

    public PublishPackageCommandValidator()
    {
        RuleFor(c => c.ProjectName).Must(name => !PersonText.HasHiddenCharacters(name)).WithMessage($"The project name {HiddenCharactersMessage}.");
        RuleForEach(c => c.TargetRoles).Must(role => !PersonText.HasHiddenCharacters(role)).WithMessage($"A target role {HiddenCharactersMessage}.");
        RuleFor(c => c.PackageSha256).Matches("^[0-9a-fA-F]{64}$").When(c => c.PackageSha256 != null).WithMessage("The SHA-256 has to be 64 hexadecimal digits.");
        ConfirmedPublicNamesRules.Add(this, c => c.ConfirmedPublicNames, c => c.PackageSha256);
        StepsAnswerRules.Add(this, c => c.Steps, c => c.StepsSha256);
    }
}
