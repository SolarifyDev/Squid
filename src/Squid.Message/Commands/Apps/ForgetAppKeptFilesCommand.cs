using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Apps;

/// <summary>
/// Says that kept files of an app are lost, so that it may start with an empty folder again. Until then its publishes there fail with <c>kept_files_gone</c>. Nothing on the server is touched: files that are there
/// after all are found and used by the next publish. A person decides it, because the app is without its data afterwards.
/// </summary>
[RequiresPermission(Permission.ProcessEdit)]
[HumanOnly]
[MessageSummary("Accept that the kept files of an app are lost, so that it can start without them.")]
[NotPlannable("only a person decides that data is lost")]
[ChangeRisk(ChangeRisk.High)]
public class ForgetAppKeptFilesCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    [ResourceScopeExempt("looked for only among the kept files of the app")]
    public int KeptFilesId { get; set; }
}

public class ForgetAppKeptFilesResponse : SquidResponse
{
}
