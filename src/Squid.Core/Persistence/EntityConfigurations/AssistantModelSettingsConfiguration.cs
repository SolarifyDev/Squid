using Squid.Core.Persistence.Entities.Assistant;

namespace Squid.Core.Persistence.EntityConfigurations;

public class AssistantModelSettingsConfiguration : IEntityTypeConfiguration<AssistantModelSettings>
{
    public void Configure(EntityTypeBuilder<AssistantModelSettings> builder)
    {
        builder.ToTable("assistant_model_settings");

        builder.HasKey(s => s.Id);

        builder.Property(s => s.Id).ValueGeneratedNever();

        builder.Property(s => s.Options).HasColumnType("jsonb").IsRequired();
    }
}
