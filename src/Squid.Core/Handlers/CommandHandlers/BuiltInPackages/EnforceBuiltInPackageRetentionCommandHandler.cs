using Squid.Core.Services.Packages.BuiltIn.Ephemeral;
using Squid.Core.Services.Packages.BuiltIn.Retention;
using Squid.Message.Commands.BuiltInPackages;

namespace Squid.Core.Handlers.CommandHandlers.BuiltInPackages;

public class EnforceBuiltInPackageRetentionCommandHandler(IBuiltInRetentionService retention, IBuiltInEphemeralPackageService ephemeral) : ICommandHandler<EnforceBuiltInPackageRetentionCommand, EnforceBuiltInPackageRetentionResponse>
{
    public async Task<EnforceBuiltInPackageRetentionResponse> Handle(IReceiveContext<EnforceBuiltInPackageRetentionCommand> context, CancellationToken cancellationToken)
    {
        var data = await retention.EnforceAllAsync(cancellationToken).ConfigureAwait(false);

        data.EphemeralReleasedCount = await ephemeral.ReleaseUnusedAsync(cancellationToken).ConfigureAwait(false);

        return new EnforceBuiltInPackageRetentionResponse { Data = data };
    }
}
