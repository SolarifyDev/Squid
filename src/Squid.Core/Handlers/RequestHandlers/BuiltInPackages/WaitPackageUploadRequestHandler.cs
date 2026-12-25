using Squid.Core.Services.Identity;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.Core.Handlers.RequestHandlers.BuiltInPackages;

public class WaitPackageUploadRequestHandler(IPackageUploadStatusService statuses, ICurrentUser currentUser) : IRequestHandler<WaitPackageUploadRequest, WaitPackageUploadResponse>
{
    public async Task<WaitPackageUploadResponse> Handle(IReceiveContext<WaitPackageUploadRequest> context, CancellationToken cancellationToken)
    {
        if (currentUser.Id is not { } userId) return new WaitPackageUploadResponse();

        return new WaitPackageUploadResponse { Data = await statuses.WaitAsync(context.Message, userId, cancellationToken).ConfigureAwait(false) };
    }
}
