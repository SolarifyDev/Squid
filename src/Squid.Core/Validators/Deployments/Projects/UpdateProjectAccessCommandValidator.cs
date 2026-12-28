using FluentValidation;
using Squid.Message.Commands.Deployments.Project;

namespace Squid.Core.Validators.Deployments.Projects;

public class UpdateProjectAccessCommandValidator : FluentMessageValidator<UpdateProjectAccessCommand>
{
    public UpdateProjectAccessCommandValidator()
    {
        RuleFor(c => c.Access).NotNull().IsInEnum();
    }
}
