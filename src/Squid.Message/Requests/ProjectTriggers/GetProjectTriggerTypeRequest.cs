using Squid.Message.Attributes;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Message.Requests.ProjectTriggers;

[MessageSummary("Describe a project trigger type and action: its configuration schema, constraints, required permissions and examples.")]
public sealed class GetProjectTriggerTypeRequest : IRequest
{
    public string TriggerType { get; set; }

    public string ActionType { get; set; }
}

public sealed class GetProjectTriggerTypeResponse : SquidResponse<ProjectTriggerTypeSpec>
{
}
