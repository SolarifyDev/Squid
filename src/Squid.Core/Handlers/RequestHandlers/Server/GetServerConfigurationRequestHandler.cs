using Squid.Core.Services.Server;
using Squid.Message.Requests.Server;

namespace Squid.Core.Handlers.RequestHandlers.Server;

public class GetServerConfigurationRequestHandler(IServerConfigurationService serverConfigurationService) : IRequestHandler<GetServerConfigurationRequest, GetServerConfigurationResponse>
{
    public Task<GetServerConfigurationResponse> Handle(IReceiveContext<GetServerConfigurationRequest> context, CancellationToken cancellationToken) => Task.FromResult(new GetServerConfigurationResponse { Data = serverConfigurationService.Get() });
}
