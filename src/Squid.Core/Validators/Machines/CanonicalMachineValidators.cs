using FluentValidation;
using Squid.Message.Commands.Machine;
using Squid.Message.Requests.Machines;

namespace Squid.Core.Validators.Machines;

/// <summary>A canonical machine request is always about one space: without one it is refused, never widened to all spaces.</summary>
public class ListMachinesRequestValidator : FluentMessageValidator<ListMachinesRequest>
{
    public ListMachinesRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class GetMachineRequestValidator : FluentMessageValidator<GetMachineRequest>
{
    public GetMachineRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

/// <summary>A canonical machine policy create or update carries the policy it writes.</summary>
public class CreateMachinePolicyCommandValidator : FluentMessageValidator<CreateMachinePolicyCommand>
{
    public CreateMachinePolicyCommandValidator()
    {
        RuleFor(c => c.MachinePolicy).NotNull();
    }
}

public class UpdateMachinePolicyCommandValidator : FluentMessageValidator<UpdateMachinePolicyCommand>
{
    public UpdateMachinePolicyCommandValidator()
    {
        RuleFor(c => c.MachinePolicy).NotNull();
    }
}
