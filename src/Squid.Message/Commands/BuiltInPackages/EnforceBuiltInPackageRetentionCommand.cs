using Squid.Message.Response;
using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Message.Commands.BuiltInPackages;

/// <summary>
/// System-triggered (recurring job) run of every space's built-in feed retention. Not exposed through a controller: it runs across spaces under the internal
/// service identity, so it carries no permission attribute or space scope.
/// </summary>
[MessageSummary("Apply built-in feed retention in every space.")]
[ChangeRisk(ChangeRisk.High)]
public class EnforceBuiltInPackageRetentionCommand : ICommand
{
}

public class EnforceBuiltInPackageRetentionResponse : SquidResponse<EnforceBuiltInPackageRetentionResponseData>
{
}

public class EnforceBuiltInPackageRetentionResponseData
{
    public int SpaceCount { get; set; }

    public int DeletedCount { get; set; }

    /// <summary>How many ephemeral versions had their file removed by the backstop (pushed longer ago than the grace period, and no running deployment uses them).</summary>
    public int EphemeralReleasedCount { get; set; }
}
