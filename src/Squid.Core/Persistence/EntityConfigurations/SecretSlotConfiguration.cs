using Squid.Core.Persistence.Entities.Secrets;

namespace Squid.Core.Persistence.EntityConfigurations;

public class SecretSlotConfiguration : IEntityTypeConfiguration<SecretSlot>
{
    public void Configure(EntityTypeBuilder<SecretSlot> builder)
    {
        builder.ToTable("secret_slot");

        builder.HasKey(s => s.Id);
    }
}
