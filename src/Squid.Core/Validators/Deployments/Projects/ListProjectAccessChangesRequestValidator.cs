using FluentValidation;
using Squid.Message.Requests.Deployments.Project;

namespace Squid.Core.Validators.Deployments.Projects;

public class ListProjectAccessChangesRequestValidator : FluentMessageValidator<ListProjectAccessChangesRequest>
{
    public ListProjectAccessChangesRequestValidator()
    {
        RuleFor(x => x.Access).NotNull().IsInEnum();
    }
}
