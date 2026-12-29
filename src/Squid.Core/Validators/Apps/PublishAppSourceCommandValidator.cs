using FluentValidation;
using Squid.Core.Middlewares.FluentMessageValidator;
using Squid.Core.Services.Git;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Validators.Apps;

/// <summary>A commit that is left out passes: the preview then says which one there is, and publishing refuses.</summary>
public class PublishAppSourceCommandValidator : FluentMessageValidator<PublishAppSourceCommand>
{
    public PublishAppSourceCommandValidator()
    {
        RuleFor(c => c.ProjectId).GreaterThan(0);
        RuleFor(c => c.SeenCommit).Must(GitNames.IsCommit).When(c => !string.IsNullOrEmpty(c.SeenCommit)).WithMessage("Give the full id of the commit.");
    }
}
