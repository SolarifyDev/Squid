using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Plans.Approvals;
using Squid.Message.Commands.Idempotency;

namespace Squid.Core.Handlers.CommandHandlers.Idempotency;

public class PurgeIdempotencyRecordsCommandHandler(IIdempotencyService idempotency, IPlanApprovals planApprovals) : ICommandHandler<PurgeIdempotencyRecordsCommand, PurgeIdempotencyRecordsResponse>
{
    public async Task<PurgeIdempotencyRecordsResponse> Handle(IReceiveContext<PurgeIdempotencyRecordsCommand> context, CancellationToken cancellationToken)
    {
        var purged = await idempotency.PurgeAsync(cancellationToken).ConfigureAwait(false);

        await planApprovals.PurgeExpiredAsync(cancellationToken).ConfigureAwait(false);

        return new PurgeIdempotencyRecordsResponse { Data = new PurgeIdempotencyRecordsResponseData { Purged = purged } };
    }
}
