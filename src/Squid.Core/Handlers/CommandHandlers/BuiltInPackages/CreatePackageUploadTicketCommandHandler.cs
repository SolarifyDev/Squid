using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Message.Commands.BuiltInPackages;

namespace Squid.Core.Handlers.CommandHandlers.BuiltInPackages;

public class CreatePackageUploadTicketCommandHandler(IPackageUploadTicketIssuer issuer) : ICommandHandler<CreatePackageUploadTicketCommand, CreatePackageUploadTicketResponse>
{
    public async Task<CreatePackageUploadTicketResponse> Handle(IReceiveContext<CreatePackageUploadTicketCommand> context, CancellationToken cancellationToken)
    {
        var data = await issuer.IssueAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new CreatePackageUploadTicketResponse { Data = data };
    }
}
