using Squid.Core.Persistence.Entities.Apps;

namespace Squid.Core.Persistence.EntityConfigurations;

public class AppAddressConfiguration : IEntityTypeConfiguration<AppAddress>
{
    public void Configure(EntityTypeBuilder<AppAddress> builder)
    {
        builder.ToTable("app_address");
        builder.HasKey(a => a.Id);
    }
}
