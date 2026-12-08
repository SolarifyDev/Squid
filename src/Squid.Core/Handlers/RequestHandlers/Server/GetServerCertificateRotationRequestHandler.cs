using Squid.Core.Services.Server;
using Squid.Message.Requests.Server;

namespace Squid.Core.Handlers.RequestHandlers.Server;

public class GetServerCertificateRotationRequestHandler(IServerCertificateRotationService rotation) : IRequestHandler<GetServerCertificateRotationRequest, GetServerCertificateRotationResponse>
{
    public async Task<GetServerCertificateRotationResponse> Handle(IReceiveContext<GetServerCertificateRotationRequest> context, CancellationToken cancellationToken)
    {
        var status = await rotation.GetStatusAsync(cancellationToken).ConfigureAwait(false);

        return new GetServerCertificateRotationResponse { Data = status };
    }
}
