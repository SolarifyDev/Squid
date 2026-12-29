using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Persistence.EntityConfigurations;

public class ServerHttpsConfiguration : IEntityTypeConfiguration<ServerHttps>
{
    public void Configure(EntityTypeBuilder<ServerHttps> builder)
    {
        builder.ToTable("server_https");
        builder.HasKey(h => h.Id);
    }
}
