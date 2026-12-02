using FluentValidation;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.ProjectGroup;

namespace Squid.Core.Validators.Deployments;

/// <summary>A canonical project, project group or environment read is always about one space: without one it is refused, never widened to all spaces.</summary>
public class ListProjectsRequestValidator : FluentMessageValidator<ListProjectsRequest>
{
    public ListProjectsRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class ListProjectGroupsRequestValidator : FluentMessageValidator<ListProjectGroupsRequest>
{
    public ListProjectGroupsRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class GetProjectGroupRequestValidator : FluentMessageValidator<GetProjectGroupRequest>
{
    public GetProjectGroupRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class ListEnvironmentsRequestValidator : FluentMessageValidator<ListEnvironmentsRequest>
{
    public ListEnvironmentsRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class GetEnvironmentRequestValidator : FluentMessageValidator<GetEnvironmentRequest>
{
    public GetEnvironmentRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}
