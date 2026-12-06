using FluentValidation;
using Squid.Message.Requests.Deployments.Channel;
using Squid.Message.Requests.Deployments.LifeCycle;
using Squid.Message.Requests.Deployments.Process;
using Squid.Message.Requests.Deployments.Variable;

namespace Squid.Core.Validators.Deployments;

/// <summary>A canonical channel, lifecycle, variable set or deployment process read is always about one space: without one it is refused, never widened to all spaces.</summary>
public class ListChannelsRequestValidator : FluentMessageValidator<ListChannelsRequest>
{
    public ListChannelsRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class GetChannelRequestValidator : FluentMessageValidator<GetChannelRequest>
{
    public GetChannelRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class ListLifecyclesRequestValidator : FluentMessageValidator<ListLifecyclesRequest>
{
    public ListLifecyclesRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class GetLifecycleDetailRequestValidator : FluentMessageValidator<GetLifecycleDetailRequest>
{
    public GetLifecycleDetailRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class ListVariableSetsRequestValidator : FluentMessageValidator<ListVariableSetsRequest>
{
    public ListVariableSetsRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class GetVariableSetDetailRequestValidator : FluentMessageValidator<GetVariableSetDetailRequest>
{
    public GetVariableSetDetailRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class ListDeploymentProcessesRequestValidator : FluentMessageValidator<ListDeploymentProcessesRequest>
{
    public ListDeploymentProcessesRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}
