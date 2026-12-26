using FluentValidation;
using Squid.Message.Commands.Deployments.Process.Step;

namespace Squid.Core.Validators.Deployments.Process.Step;

public class DeleteDeploymentStepCommandValidator : FluentMessageValidator<DeleteDeploymentStepCommand>
{
    public DeleteDeploymentStepCommandValidator()
    {
        RuleFor(c => c.ProcessId).GreaterThan(0).When(c => c.ProcessId.HasValue);
        RuleFor(c => c.RunbookId).GreaterThan(0).When(c => c.RunbookId.HasValue);
        RuleFor(c => c.ProjectId).GreaterThan(0).When(c => c.ProjectId.HasValue);

        // Ordinary deployments report unmatched IDs in FailIds, including in a partially successful batch.
        When(c => c.RunbookId.HasValue, () =>
        {
            RuleFor(c => c.Ids).NotEmpty();
            RuleForEach(c => c.Ids).GreaterThan(0);
        }).Otherwise(() => RuleFor(c => c.Ids).NotNull());
    }
}
