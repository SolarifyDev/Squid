using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.ResourceTypes;
using Squid.Message.Commands.Deployments.Account;

namespace Squid.Core.Handlers.CommandHandlers.Deployments.Account;

public class UpdateDeploymentAccountCommandHandler : ICommandHandler<UpdateDeploymentAccountCommand, UpdateDeploymentAccountResponse>
{
    private readonly IDeploymentAccountService _service;
    private readonly IResourceTypeService _resourceTypes;

    public UpdateDeploymentAccountCommandHandler(IDeploymentAccountService service, IResourceTypeService resourceTypes)
    {
        _service = service;
        _resourceTypes = resourceTypes;
    }

    public async Task<UpdateDeploymentAccountResponse> Handle(IReceiveContext<UpdateDeploymentAccountCommand> context, CancellationToken cancellationToken)
    {
        var warnings = await _resourceTypes.PrepareForSaveAsync(context.Message, cancellationToken).ConfigureAwait(false);

        var result = await _service.UpdateAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new UpdateDeploymentAccountResponse
        {
            Warnings = warnings,
            Data = result
        };
    }
}
