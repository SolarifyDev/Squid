using FluentValidation;
using Squid.Message.Commands.AiAgents;

namespace Squid.Core.Validators.AiAgents;

/// <summary>Both values are set at once, each one of its defined values.</summary>
public class UpdateSpaceAgentPolicyCommandValidator : FluentMessageValidator<UpdateSpaceAgentPolicyCommand>
{
    public UpdateSpaceAgentPolicyCommandValidator()
    {
        RuleFor(c => c.SpaceId).NotNull().GreaterThan(0).WithMessage("Send the space in the X-Space-Id header");
        RuleFor(c => c.AgentAccess).IsInEnum();
        RuleFor(c => c.MediumRiskMode).IsInEnum();
    }
}
