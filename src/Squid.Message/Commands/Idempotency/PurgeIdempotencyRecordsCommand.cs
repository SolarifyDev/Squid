using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Idempotency;

/// <summary>System-triggered sweep: deletes the idempotency records older than the retention period, after which a key may be used again. Not exposed via a controller.</summary>
[MessageSummary("Delete idempotency records older than the retention period.")]
[ChangeRisk(ChangeRisk.Low)]
public class PurgeIdempotencyRecordsCommand : ICommand
{
}

public class PurgeIdempotencyRecordsResponse : SquidResponse<PurgeIdempotencyRecordsResponseData>
{
}

public class PurgeIdempotencyRecordsResponseData
{
    public int Purged { get; set; }
}
