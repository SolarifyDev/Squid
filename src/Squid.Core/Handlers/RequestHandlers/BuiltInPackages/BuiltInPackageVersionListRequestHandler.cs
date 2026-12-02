using Squid.Core.Services.Packages.BuiltIn;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.Core.Handlers.RequestHandlers.BuiltInPackages;

public class BuiltInPackageVersionListRequestHandler(IBuiltInPackageQueryService query) : IRequestHandler<BuiltInPackageVersionListRequest, BuiltInPackageVersionListResponse>
{
    public async Task<BuiltInPackageVersionListResponse> Handle(IReceiveContext<BuiltInPackageVersionListRequest> context, CancellationToken cancellationToken)
    {
        var page = await query.ListVersionPageAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new BuiltInPackageVersionListResponse { Data = page };
    }
}
