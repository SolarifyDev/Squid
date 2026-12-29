using Squid.Core.Persistence.Entities.Apps;

namespace Squid.Core.Persistence.EntityConfigurations;

public class AppDatabaseWorkConfiguration : IEntityTypeConfiguration<AppDatabaseWork>
{
    public void Configure(EntityTypeBuilder<AppDatabaseWork> builder)
    {
        builder.ToTable("app_database_work");
        builder.HasKey(w => w.Id);
    }
}
