using Squid.Core.Services.Deployments.Environments;
using Squid.Message.Commands.Deployments.Environment;

namespace Squid.Core.Handlers.CommandHandlers.Deployments.Environment;

public class UpdateEnvironmentProtectionCommandHandler : ICommandHandler<UpdateEnvironmentProtectionCommand, UpdateEnvironmentProtectionResponse>
{
    private readonly IEnvironmentService _environmentService;

    public UpdateEnvironmentProtectionCommandHandler(IEnvironmentService environmentService)
    {
        _environmentService = environmentService;
    }

    public async Task<UpdateEnvironmentProtectionResponse> Handle(IReceiveContext<UpdateEnvironmentProtectionCommand> context, CancellationToken cancellationToken)
    {
        var environment = await _environmentService.UpdateEnvironmentProtectionAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new UpdateEnvironmentProtectionResponse { Data = new UpdateEnvironmentProtectionResponseData { Environment = environment } };
    }
}
