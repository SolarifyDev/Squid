using Squid.Core.Persistence.Entities.Apps;

namespace Squid.Core.Persistence.EntityConfigurations;

public class ServerVolumeConfiguration : IEntityTypeConfiguration<ServerVolume>
{
    public void Configure(EntityTypeBuilder<ServerVolume> builder)
    {
        builder.ToTable("server_volume");
        builder.HasKey(v => v.Id);
    }
}
