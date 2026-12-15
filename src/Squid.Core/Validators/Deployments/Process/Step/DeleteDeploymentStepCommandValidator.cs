using FluentValidation;
using Squid.Message.Commands.Deployments.Process.Step;

namespace Squid.Core.Validators.Deployments.Process.Step;

public class DeleteDeploymentStepCommandValidator : FluentMessageValidator<DeleteDeploymentStepCommand>
{
    public DeleteDeploymentStepCommandValidator()
    {
        RuleFor(c => c.Ids).NotEmpty();
        RuleForEach(c => c.Ids).GreaterThan(0);
        RuleFor(c => c.ProcessId).GreaterThan(0).When(c => c.ProcessId.HasValue);
        RuleFor(c => c.RunbookId).GreaterThan(0).When(c => c.RunbookId.HasValue);
        RuleFor(c => c.ProjectId).GreaterThan(0).When(c => c.ProjectId.HasValue);
    }
}
