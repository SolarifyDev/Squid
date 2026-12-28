using FluentValidation;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Models.Deployments.Runbook;

namespace Squid.Core.Validators.Deployments.Runbooks;

public class UpdateRunbookCommandValidator : FluentMessageValidator<UpdateRunbookCommand>
{
    public UpdateRunbookCommandValidator()
    {
        RuleFor(c => c.Id).GreaterThan(0);
        RuleFor(c => c.ProjectId).GreaterThan(0);
        RuleFor(c => c.SpaceId).GreaterThan(0)
            .When(c => c.SpaceId.HasValue);
        RuleFor(c => c.Runbook).NotNull();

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

        RuleForEach(c => c.Runbook.AllowedEnvironmentIds)
            .GreaterThan(0)
            .WithMessage("Allowed environment IDs must be positive integers.")
            .When(c => c.Runbook != null && c.Runbook.AllowedEnvironmentIds != null);

        RuleFor(c => c.Runbook.RunRetentionPolicy)
            .Must(policy => policy.Mode switch
            {
                RunbookRunRetentionMode.Default or RunbookRunRetentionMode.Forever => policy.Quantity == null,
                RunbookRunRetentionMode.Runs or RunbookRunRetentionMode.Days => policy.Quantity > 0,
                _ => false
            })
            .WithMessage("Choose the default policy, keep runs forever, or enter a positive number of runs or days.")
            .When(c => c.Runbook != null && c.Runbook.RunRetentionPolicy != null);
    }
}
