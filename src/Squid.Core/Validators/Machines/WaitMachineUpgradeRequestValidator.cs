using FluentValidation;
using Squid.Message.Requests.Machines;

namespace Squid.Core.Validators.Machines;

public class WaitMachineUpgradeRequestValidator : FluentMessageValidator<WaitMachineUpgradeRequest>
{
    public WaitMachineUpgradeRequestValidator()
    {
        RuleFor(r => r.WaitSeconds).InclusiveBetween(WaitMachineUpgradeRequest.MinWaitSeconds, WaitMachineUpgradeRequest.MaxWaitSeconds);
    }
}
