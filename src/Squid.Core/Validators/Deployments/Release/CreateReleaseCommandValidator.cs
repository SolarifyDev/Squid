using FluentValidation;
using Squid.Message.Commands.Deployments.Release;

namespace Squid.Core.Validators.Deployments.Release;

public class CreateReleaseCommandValidator : FluentMessageValidator<CreateReleaseCommand>
{
    public CreateReleaseCommandValidator()
    {
        // An empty version is worked out from the channel's latest release, and channel 0 is the project's default channel (ReleaseDraftResolver).
        RuleFor(c => c.Version).MaximumLength(349);
        RuleFor(c => c.Version).NotEmpty().When(c => c.IsHistoricalImport);
        RuleFor(c => c.ProjectId).GreaterThan(0);
        RuleFor(c => c.ChannelId).GreaterThanOrEqualTo(0);

        RuleForEach(c => c.SelectedPackages).ChildRules(pkg =>
        {
            pkg.RuleFor(x => x.ActionName).NotEmpty();
            pkg.RuleFor(x => x.Version).NotEmpty();
            pkg.RuleFor(x => x.PackageReferenceName).NotEmpty();
            pkg.RuleFor(x => x.FeedId).GreaterThan(0);
        });
    }
}
