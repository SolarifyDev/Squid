using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;
using Squid.Message.Response;

namespace Squid.Message.Commands.Publishing;

/// <summary>
/// Sends chosen files of a stored version to the model an administrator set up, and answers the question at once; the answer is made by a server and kept. Only a person asks, and what they agree to is one receiver: it is
/// refused when the model is not the named one any more. For whoever may publish the package. A question that is open already, or was answered for the same file and model, is answered as it is.
/// </summary>
[RequiresPermission(Permission.FeedView)]
[RequiresPermission(Permission.MachineView)]
[RequiresPermission(Permission.ProjectCreate, UnlessNamed = nameof(ProjectId))]
[RequiresPermission(Permission.ProcessEdit)]
[RequiresPermission(Permission.ReleaseCreate)]
[RequiresPermission(Permission.ReleaseEdit)]
[RequiresPermission(Permission.DeploymentCreate)]
[HumanOnly]
[MessageSummary("Ask the configured AI model what is missing to publish a package.")]
[ChangeRisk(ChangeRisk.High)]
public class RequestPackageAdviceCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    /// <summary>The app (its project) this would be a new version of; left out for a new app.</summary>
    [ResourceScope(ResourceKind.Project)]
    public int? ProjectId { get; set; }

    public string PackageId { get; set; }

    public string Version { get; set; }

    /// <summary>The version's file, by its SHA-256 in hexadecimal: a version can be uploaded again with another file.</summary>
    public string PackageSha256 { get; set; }

    /// <summary>Where the person was told the files go, as the advice names it.</summary>
    public string Provider { get; set; }

    public string Model { get; set; }
}

public class RequestPackageAdviceResponse : SquidResponse<PackageAdviceDto>
{
}

/// <summary>Stops the open question about a version, whoever asked it; nothing more is sent. Without one, nothing happens. For whoever may ask.</summary>
[RequiresPermission(Permission.FeedView)]
[RequiresPermission(Permission.MachineView)]
[RequiresPermission(Permission.ProjectCreate, UnlessNamed = nameof(ProjectId))]
[RequiresPermission(Permission.ProcessEdit)]
[RequiresPermission(Permission.ReleaseCreate)]
[RequiresPermission(Permission.ReleaseEdit)]
[RequiresPermission(Permission.DeploymentCreate)]
[HumanOnly]
[MessageSummary("Cancel the open question to the AI model about a package.")]
[ChangeRisk(ChangeRisk.Low)]
public class CancelPackageAdviceCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int? ProjectId { get; set; }

    public string PackageId { get; set; }

    public string Version { get; set; }
}

public class CancelPackageAdviceResponse : SquidResponse<PackageAdviceDto>
{
}

/// <summary>System-triggered: asks the model. Not exposed via a controller; it names a question and nothing else, and does nothing for one that is over or that another server has.</summary>
[MessageSummary("Answer a question about a package.")]
[ChangeRisk(ChangeRisk.High)]
public class AnswerPackageAdviceCommand : ICommand
{
    public int AdviceId { get; set; }
}

public class AnswerPackageAdviceResponse : SquidResponse
{
}

/// <summary>System-triggered sweep: queues the questions nobody works on any more, such as after a restart, ends the ones that were left too often, and deletes old failed ones. Not exposed via a controller.</summary>
[MessageSummary("Continue the questions about packages after a server stopped.")]
[ChangeRisk(ChangeRisk.High)]
public class SweepPackageAdviceCommand : ICommand
{
}

public class SweepPackageAdviceResponse : SquidResponse
{
}
