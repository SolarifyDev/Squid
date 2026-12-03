using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Message.Requests.ProjectTriggers;

public sealed class GetProjectTriggerTimeZonesRequest : ProjectTriggerProjectScope, IRequest
{
}

public sealed record ProjectTriggerTimeZone(string Id, string DisplayName, int StandardOffsetMinutes);

public sealed class GetProjectTriggerTimeZonesResponse : SquidResponse<List<ProjectTriggerTimeZone>>
{
}
