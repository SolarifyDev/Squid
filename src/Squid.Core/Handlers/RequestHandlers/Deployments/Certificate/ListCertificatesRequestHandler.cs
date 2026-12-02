using Squid.Core.Services.Deployments.Certificates;
using Squid.Message.Requests.Deployments.Certificate;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Certificate;

public class ListCertificatesRequestHandler(ICertificateService service) : IRequestHandler<ListCertificatesRequest, ListCertificatesResponse>
{
    public async Task<ListCertificatesResponse> Handle(IReceiveContext<ListCertificatesRequest> context, CancellationToken cancellationToken)
    {
        return await service.ListCertificatesAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
