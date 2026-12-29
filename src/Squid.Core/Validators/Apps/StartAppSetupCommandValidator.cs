using FluentValidation;
using Squid.Core.Services.Git;
using Squid.Core.Services.Plans;
using Squid.Core.Validators.Publishing;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Validators.Apps;

/// <summary>What <see cref="PublishAppCommandValidator"/> asks, so a person hears of a mistake at once and not from the run.</summary>
public class StartAppSetupCommandValidator : FluentMessageValidator<StartAppSetupCommand>
{
    private const int MaxTokenLength = 4096;

    public StartAppSetupCommandValidator()
    {
        When(c => c.SourceAddress == null, () =>
        {
            RuleFor(c => c.PackageId).NotEmpty().WithMessage("Say which package to publish.");
            RuleFor(c => c.Version).NotEmpty().WithMessage("Say which version to publish.");
        }).Otherwise(() =>
        {
            RuleFor(c => c.SourceAddress).Must(address => GitAddress.TryRead(address, out _)).WithMessage("This is not the https address of a repository or of a folder in it.");
            RuleFor(c => c.Version).Empty().WithMessage("Give a version or the address of a repository, not both.");
            RuleFor(c => c.PackageSha256).Empty().WithMessage("The SHA-256 of a file goes with a version, not with the address of a repository.");
            RuleFor(c => c.PackageId).Empty().When(c => c.ProjectId != null).WithMessage("A new version of an app always uses the app's own package.");
        });

        RuleFor(c => c.AccessToken).Must(IsToken).When(c => c.AccessToken != null).WithMessage("This is not an access token: it has to be one word of letters, digits and signs.");
        RuleFor(c => c.AccessToken).Null().When(c => c.SourceAddress == null).WithMessage("An access token goes with the address of a repository.");
        RuleFor(c => c.AccessTokenUser).Must(user => IsToken(user) && !user.Contains(':')).When(c => c.AccessTokenUser != null).WithMessage("The user name of an access token has to be one word without a colon.");
        RuleFor(c => c.AccessTokenUser).Null().When(c => c.AccessToken == null).WithMessage("A user name goes with an access token.");
        RuleFor(c => c.Name).MaximumLength(PublishAppCommandValidator.MaxNameLength).Must(name => !PersonText.HasHiddenCharacters(name)).WithMessage($"The app name {PublishPackageCommandValidator.HiddenCharactersMessage}.");
        RuleFor(c => c.ContainerPort).InclusiveBetween(1, 65535).When(c => c.ContainerPort != null).WithMessage("The port has to be between 1 and 65535.");
        RuleFor(c => c.PackageSha256).Matches("^[0-9a-fA-F]{64}$").When(c => c.PackageSha256 != null).WithMessage("The SHA-256 has to be 64 hexadecimal digits.");
        ConfirmedPublicNamesRules.Add(this, c => c.ConfirmedPublicNames, c => c.PackageSha256);
        StepsAnswerRules.Add(this, c => c.Steps, c => c.StepsSha256);
    }

    // Checked trimmed, as it is used: a copied token often brings a line end.
    private static bool IsToken(string text) => text.Trim() is { Length: > 0 and <= MaxTokenLength } token && token.All(c => c is > ' ' and <= '~');
}
