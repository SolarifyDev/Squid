using Squid.Core.Services.Packages.Storage;
using Squid.Message.Requests.PackageStorage;

namespace Squid.Core.Handlers.RequestHandlers.PackageStorage;

public class PackageStoreListRequestHandler(IPackageStoreService service) : IRequestHandler<PackageStoreListRequest, PackageStoreListResponse>
{
    public async Task<PackageStoreListResponse> Handle(IReceiveContext<PackageStoreListRequest> context, CancellationToken cancellationToken)
    {
        var page = await service.ListPageAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new PackageStoreListResponse { Data = page };
    }
}
