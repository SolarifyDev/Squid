using Squid.Message.Attributes;
using Squid.Message.Models.Server;
using Squid.Message.Response;

namespace Squid.Message.Requests.Server;

/// <summary>Reads the server's connection details; any signed-in caller may, as on the legacy route.</summary>
[MessageSummary("Get the server's connection settings for agents.")]
public class GetServerConfigurationRequest : IRequest
{
}

public class GetServerConfigurationResponse : SquidResponse<ServerConfigurationDto>
{
}
