using Squid.Message.Enums.Publishing;

namespace Squid.Message.Models.Publishing;

/// <summary>What an AI suggests for publishing a stored version, and whether and where it can be asked.</summary>
public class PackageAdviceDto
{
    /// <summary>Whether somebody may ask now: an administrator set up a model and switched it on, and the space lets AI agents in.</summary>
    public bool Available { get; set; }

    /// <summary>The server the files would be sent to, to be shown before anybody asks; null when nobody can.</summary>
    public string Provider { get; set; }

    public string Model { get; set; }

    /// <summary>The question asked last about this very file; null, like all that follows, when nobody asked.</summary>
    public int? Id { get; set; }

    public PackageAdviceStatus? Status { get; set; }

    /// <summary>Why it failed (<see cref="PackageAdviceResultCodes"/>); null otherwise.</summary>
    public string ResultCode { get; set; }

    public List<PackageProposal> Proposals { get; set; } = [];

    public DateTimeOffset? CreatedDate { get; set; }

    public DateTimeOffset? FinishedDate { get; set; }
}
