using FluentValidation;
using Squid.Message.Requests.AiAgents;

namespace Squid.Core.Validators.AiAgents;

/// <summary>The policy is a space's own: the space comes from X-Space-Id (checked against the caller's membership), never from the query string.</summary>
public class GetSpaceAgentPolicyRequestValidator : FluentMessageValidator<GetSpaceAgentPolicyRequest>
{
    public GetSpaceAgentPolicyRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull().GreaterThan(0).WithMessage("Send the space in the X-Space-Id header");
    }
}
