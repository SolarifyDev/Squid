using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Server;
using Squid.Message.Response;

namespace Squid.Message.Requests.Server;

/// <summary>Reads how far the server's certificate rotation has got: the certificates involved and, per agent, whether it has confirmed the next one.</summary>
[RequiresPermission(Permission.AdministerSystem)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("Get the server certificate rotation status.")]
public class GetServerCertificateRotationRequest : IRequest
{
}

public class GetServerCertificateRotationResponse : SquidResponse<ServerCertificateRotationDto>
{
}
