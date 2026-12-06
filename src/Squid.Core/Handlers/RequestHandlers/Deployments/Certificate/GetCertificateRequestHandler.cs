using Squid.Core.Services.Deployments.Certificates;
using Squid.Message.Requests.Deployments.Certificate;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Certificate;

public class GetCertificateRequestHandler(ICertificateService service) : IRequestHandler<GetCertificateRequest, GetCertificateResponse>
{
    public async Task<GetCertificateResponse> Handle(IReceiveContext<GetCertificateRequest> context, CancellationToken cancellationToken)
    {
        return await service.GetCertificateAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
