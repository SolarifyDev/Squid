using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.ResourceTypes;
using Squid.Message.Commands.Deployments.Account;

namespace Squid.Core.Handlers.CommandHandlers.Deployments.Account;

public class CreateDeploymentAccountCommandHandler : ICommandHandler<CreateDeploymentAccountCommand, CreateDeploymentAccountResponse>
{
    private readonly IDeploymentAccountService _service;
    private readonly IResourceTypeService _resourceTypes;

    public CreateDeploymentAccountCommandHandler(IDeploymentAccountService service, IResourceTypeService resourceTypes)
    {
        _service = service;
        _resourceTypes = resourceTypes;
    }

    public async Task<CreateDeploymentAccountResponse> Handle(IReceiveContext<CreateDeploymentAccountCommand> context, CancellationToken cancellationToken)
    {
        var warnings = await _resourceTypes.PrepareForSaveAsync(context.Message, cancellationToken).ConfigureAwait(false);

        var result = await _service.CreateAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new CreateDeploymentAccountResponse
        {
            Warnings = warnings,
            Data = result
        };
    }
}
