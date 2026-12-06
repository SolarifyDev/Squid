using Squid.Core.Services.Idempotency;
using Squid.Message.Commands.Idempotency;

namespace Squid.Core.Handlers.CommandHandlers.Idempotency;

public class PurgeIdempotencyRecordsCommandHandler(IIdempotencyService idempotency) : ICommandHandler<PurgeIdempotencyRecordsCommand, PurgeIdempotencyRecordsResponse>
{
    public async Task<PurgeIdempotencyRecordsResponse> Handle(IReceiveContext<PurgeIdempotencyRecordsCommand> context, CancellationToken cancellationToken)
    {
        var purged = await idempotency.PurgeAsync(cancellationToken).ConfigureAwait(false);

        return new PurgeIdempotencyRecordsResponse { Data = new PurgeIdempotencyRecordsResponseData { Purged = purged } };
    }
}
