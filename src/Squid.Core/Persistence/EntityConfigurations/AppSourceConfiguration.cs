using Squid.Core.Persistence.Entities.Apps;

namespace Squid.Core.Persistence.EntityConfigurations;

public class AppSourceConfiguration : IEntityTypeConfiguration<AppSource>
{
    public void Configure(EntityTypeBuilder<AppSource> builder)
    {
        builder.ToTable("app_source");
        builder.HasKey(s => s.Id);
    }
}
