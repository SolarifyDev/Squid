using FluentValidation;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.Core.Validators.BuiltInPackages;

public class WaitPackageUploadRequestValidator : FluentMessageValidator<WaitPackageUploadRequest>
{
    public WaitPackageUploadRequestValidator()
    {
        RuleFor(r => r.TicketId).NotEmpty();
        RuleFor(r => r.WaitSeconds).InclusiveBetween(WaitPackageUploadRequest.MinWaitSeconds, WaitPackageUploadRequest.MaxWaitSeconds);
    }
}
