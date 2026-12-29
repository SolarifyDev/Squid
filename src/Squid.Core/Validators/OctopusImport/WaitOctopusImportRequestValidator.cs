using FluentValidation;
using Squid.Message.Requests.OctopusImport;

namespace Squid.Core.Validators.OctopusImport;

public class WaitOctopusImportRequestValidator : FluentMessageValidator<WaitOctopusImportRequest>
{
    public WaitOctopusImportRequestValidator()
    {
        RuleFor(r => r.WaitSeconds).InclusiveBetween(WaitOctopusImportRequest.MinWaitSeconds, WaitOctopusImportRequest.MaxWaitSeconds);
    }
}
