using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Secrets;

/// <summary>System-triggered sweep: deletes the secret slots that expired, their encrypted values with them. Not exposed via a controller.</summary>
[MessageSummary("Delete secret slots that expired, with their values.")]
[ChangeRisk(ChangeRisk.Low)]
public class PurgeSecretSlotsCommand : ICommand
{
}

public class PurgeSecretSlotsResponse : SquidResponse<PurgeSecretSlotsResponseData>
{
}

public class PurgeSecretSlotsResponseData
{
    public int Purged { get; set; }
}
