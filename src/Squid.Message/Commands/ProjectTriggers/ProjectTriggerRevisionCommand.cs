using Squid.Message.Attributes;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Message.Commands.ProjectTriggers;

public abstract class ProjectTriggerRevisionCommand : ProjectTriggerProjectScope, ICommand
{
    [FromRouteValue("id")]
    public int TriggerId { get; set; }

    public int ExpectedRevision { get; set; }
}
