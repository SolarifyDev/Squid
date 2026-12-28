using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Persistence.EntityConfigurations;

public class ProjectAccessSettingConfiguration : IEntityTypeConfiguration<ProjectAccessSetting>
{
    public void Configure(EntityTypeBuilder<ProjectAccessSetting> builder)
    {
        builder.ToTable("project_access");

        builder.HasKey(a => a.ProjectId);
        builder.Property(a => a.ProjectId).ValueGeneratedNever();
    }
}
