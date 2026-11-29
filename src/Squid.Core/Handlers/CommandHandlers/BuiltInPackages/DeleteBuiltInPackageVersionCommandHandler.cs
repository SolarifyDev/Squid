using Squid.Core.Services.Packages.BuiltIn.Retention;
using Squid.Message.Commands.BuiltInPackages;

namespace Squid.Core.Handlers.CommandHandlers.BuiltInPackages;

public class DeleteBuiltInPackageVersionCommandHandler(IBuiltInPackageDeletionService deletion) : ICommandHandler<DeleteBuiltInPackageVersionCommand, DeleteBuiltInPackageVersionResponse>
{
    public async Task<DeleteBuiltInPackageVersionResponse> Handle(IReceiveContext<DeleteBuiltInPackageVersionCommand> context, CancellationToken cancellationToken)
    {
        await deletion.DeleteVersionAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new DeleteBuiltInPackageVersionResponse { Data = new DeleteBuiltInPackageVersionResponseData { Deleted = true } };
    }
}
