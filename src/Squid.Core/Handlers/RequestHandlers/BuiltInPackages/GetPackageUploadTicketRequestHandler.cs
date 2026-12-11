using Squid.Core.Services.Identity;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.Core.Handlers.RequestHandlers.BuiltInPackages;

public class GetPackageUploadTicketRequestHandler(IPackageUploadStatusService statuses, ICurrentUser currentUser) : IRequestHandler<GetPackageUploadTicketRequest, GetPackageUploadTicketResponse>
{
    public async Task<GetPackageUploadTicketResponse> Handle(IReceiveContext<GetPackageUploadTicketRequest> context, CancellationToken cancellationToken)
    {
        if (currentUser.Id is not { } userId) return new GetPackageUploadTicketResponse();

        return new GetPackageUploadTicketResponse { Data = await statuses.GetAsync(context.Message.TicketId, userId, cancellationToken).ConfigureAwait(false) };
    }
}
