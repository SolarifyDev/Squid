using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Apps;

/// <summary>
/// Deletes files Squid kept for an app from its server, for good. Refused (409) while a container has them, and unless the app's name is typed as the list shows it. It works for an app that was deleted too:
/// its files stay on the server until a person deletes them here.
/// </summary>
[RequiresPermission(Permission.ProjectDelete)]
[HumanOnly]
[MessageSummary("Delete files kept for an app from its server, for good.")]
[NotPlannable("only a person deletes the data of an app")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteAppKeptFilesCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    [FromRouteValue("projectId")]
    public int ProjectId { get; set; }

    [ResourceScopeExempt("looked for only among the kept files of the app")]
    [FromRouteValue("keptFilesId")]
    public int KeptFilesId { get; set; }

    /// <summary>The name of the app, typed by the person.</summary>
    public string AppName { get; set; }

    /// <summary>Only takes the files off the list, for a server that is no longer in Squid: nobody can ask it any more. Whatever is on it stays. Refused (409) while Squid has the server.</summary>
    public bool ServerIsGone { get; set; }
}

public class DeleteAppKeptFilesResponse : SquidResponse
{
}
