using FluentValidation;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Message.Commands.Deployments.Runbook;

namespace Squid.Core.Validators.Deployments.Runbooks;

public class CreateRunbookCommandValidator : FluentMessageValidator<CreateRunbookCommand>
{
    public CreateRunbookCommandValidator()
    {
        RuleFor(c => c.Runbook).NotNull();

        RuleFor(c => c.Runbook.ProjectId).GreaterThan(0)
            .When(c => c.Runbook != null);

        RuleFor(c => c.SpaceId).NotNull().GreaterThan(0)
            .OverridePropertyName("Runbook.SpaceId")
            .When(c => c.Runbook != null);

        RuleFor(c => c.Runbook.Name).NotEmpty().MaximumLength(RunbookInputNormalizer.NameMaxLength)
            .When(c => c.Runbook != null);

        RuleFor(c => c.Runbook.Description).MaximumLength(RunbookInputNormalizer.DescriptionMaxLength)
            .When(c => c.Runbook != null);

        RuleFor(c => c.Runbook.Tags).Must(tags => tags == null || tags.Count <= RunbookInputNormalizer.TagsMaxCount)
            .WithMessage($"A Runbook can have at most {RunbookInputNormalizer.TagsMaxCount} tags.")
            .When(c => c.Runbook != null);

        RuleForEach(c => c.Runbook.Tags)
            .Must(tag => tag == null || tag.Trim().Length <= RunbookInputNormalizer.TagMaxLength)
            .WithMessage($"Runbook tags must be at most {RunbookInputNormalizer.TagMaxLength} characters.")
            .When(c => c.Runbook != null && c.Runbook.Tags != null);
    }
}
