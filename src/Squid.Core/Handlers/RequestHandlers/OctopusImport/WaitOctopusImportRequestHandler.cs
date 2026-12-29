using Squid.Core.Services.OctopusImport;
using Squid.Message.Requests.OctopusImport;

namespace Squid.Core.Handlers.RequestHandlers.OctopusImport;

public sealed class WaitOctopusImportRequestHandler(IOctopusImportWaiter waiter) : IRequestHandler<WaitOctopusImportRequest, WaitOctopusImportResponse>
{
    public async Task<WaitOctopusImportResponse> Handle(IReceiveContext<WaitOctopusImportRequest> context, CancellationToken cancellationToken) => new() { Data = await waiter.WaitAsync(context.Message, cancellationToken).ConfigureAwait(false) };
}
