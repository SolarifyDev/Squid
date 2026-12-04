using Squid.Message.Enums.Account;
using Squid.Message.Enums.AiAgents;

namespace Squid.Message.Models.AiAgents;

/// <summary>
/// What an AI agent needs to know before it acts: which contract it talks to (<see cref="AgentContractVersion"/>, the server version and public
/// URL, so one instance can be told from another), who it is calling as, the spaces it can work in with each one's agent policy, and the space
/// its <c>X-Space-Id</c> header names when the caller is a member of it.
/// </summary>
public class AgentContextDto
{
    /// <summary>The version of the agent contract (context, operation search and description) this server speaks; raised only on a breaking change.</summary>
    public const int CurrentContractVersion = 1;

    public int AgentContractVersion { get; set; }

    public string ServerVersion { get; set; }

    /// <summary>The server's public URL as configured; empty when none is.</summary>
    public string ServerUrl { get; set; }

    public AgentCallerDto Caller { get; set; }

    /// <summary>The space the request's <c>X-Space-Id</c> header names, when it is one of <see cref="Spaces"/>; null otherwise.</summary>
    public int? DefaultSpaceId { get; set; }

    public List<AgentSpaceDto> Spaces { get; set; } = new();
}

/// <summary>Who the call is made as: the user, the API key that authenticated it (none for a session), and how the server classifies the call.</summary>
public class AgentCallerDto
{
    public int? UserId { get; set; }

    public string UserName { get; set; }

    public int? ApiKeyId { get; set; }

    public ApiKeyKind? ApiKeyKind { get; set; }

    public CallerOrigin Origin { get; set; }
}

/// <summary>A space the caller is a member of, and what AI agents may do in it now.</summary>
public class AgentSpaceDto
{
    public int Id { get; set; }

    public string Name { get; set; }

    public string Slug { get; set; }

    public SpaceAgentPolicyDto Policy { get; set; }
}
