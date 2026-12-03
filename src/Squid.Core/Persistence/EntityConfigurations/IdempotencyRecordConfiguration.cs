using Squid.Core.Persistence.Entities.Idempotency;

namespace Squid.Core.Persistence.EntityConfigurations;

public class IdempotencyRecordConfiguration : IEntityTypeConfiguration<IdempotencyRecord>
{
    public void Configure(EntityTypeBuilder<IdempotencyRecord> builder)
    {
        builder.ToTable("idempotency_record");

        builder.HasKey(r => r.Id);

        builder.Property(r => r.ResponseJson).HasColumnType("jsonb");
    }
}
