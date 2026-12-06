using Squid.Message.Enums.AiAgents;

namespace Squid.Core.Persistence.Entities.AiAgents;

/// <summary>A space's own setting of what AI agents may do there; <see cref="Id"/> is the space id. A space without a row uses the server defaults, as does a null value.</summary>
public class SpaceAgentPolicy : IEntity<int>, IAuditable
{
    public int Id { get; set; }

    public AgentAccess? AgentAccess { get; set; }

    public MediumRiskMode? MediumRiskMode { get; set; }

    // IAuditable
    public DateTimeOffset CreatedDate { get; set; }
    public int CreatedBy { get; set; }
    public DateTimeOffset LastModifiedDate { get; set; }
    public int LastModifiedBy { get; set; }
}
