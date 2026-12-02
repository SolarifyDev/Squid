using Squid.Core.Services.Packages.BuiltIn;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.Core.Handlers.RequestHandlers.BuiltInPackages;

public class BuiltInPackageListRequestHandler(IBuiltInPackageQueryService query) : IRequestHandler<BuiltInPackageListRequest, BuiltInPackageListResponse>
{
    public async Task<BuiltInPackageListResponse> Handle(IReceiveContext<BuiltInPackageListRequest> context, CancellationToken cancellationToken)
    {
        var page = await query.ListPackagePageAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new BuiltInPackageListResponse { Data = page };
    }
}
