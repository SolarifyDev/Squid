using Squid.Core.Persistence.Entities.AiAgents;

namespace Squid.Core.Persistence.EntityConfigurations;

public class SpaceAgentPolicyConfiguration : IEntityTypeConfiguration<SpaceAgentPolicy>
{
    public void Configure(EntityTypeBuilder<SpaceAgentPolicy> builder)
    {
        builder.ToTable("space_agent_policy");

        builder.HasKey(p => p.Id);

        builder.Property(p => p.Id).HasColumnName("space_id").ValueGeneratedNever();
        builder.Property(p => p.AgentAccess).HasColumnType("smallint");
        builder.Property(p => p.MediumRiskMode).HasColumnType("smallint");
    }
}
