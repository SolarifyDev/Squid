using Squid.Core.Services.Packages.Storage;
using Squid.Message.Requests.PackageStorage;

namespace Squid.Core.Handlers.RequestHandlers.PackageStorage;

public class PackageStoreProviderListRequestHandler(IPackageStoreService service) : IRequestHandler<PackageStoreProviderListRequest, PackageStoreProviderListResponse>
{
    public Task<PackageStoreProviderListResponse> Handle(IReceiveContext<PackageStoreProviderListRequest> context, CancellationToken cancellationToken)
    {
        return Task.FromResult(new PackageStoreProviderListResponse { Data = service.DescribeProviderPage(context.Message) });
    }
}
