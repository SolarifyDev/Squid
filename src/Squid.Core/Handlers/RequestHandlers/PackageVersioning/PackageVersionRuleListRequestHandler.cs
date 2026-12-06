using Squid.Core.Services.Packages.Versioning;
using Squid.Message.Requests.PackageVersioning;

namespace Squid.Core.Handlers.RequestHandlers.PackageVersioning;

public class PackageVersionRuleListRequestHandler(IPackageVersionRuleService rules) : IRequestHandler<PackageVersionRuleListRequest, PackageVersionRuleListResponse>
{
    public async Task<PackageVersionRuleListResponse> Handle(IReceiveContext<PackageVersionRuleListRequest> context, CancellationToken cancellationToken)
    {
        var page = await rules.ListRulePageAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new PackageVersionRuleListResponse { Data = page };
    }
}
