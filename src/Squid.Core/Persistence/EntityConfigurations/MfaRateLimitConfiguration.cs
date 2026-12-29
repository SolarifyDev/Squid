using Squid.Core.Persistence.Entities.Account;

namespace Squid.Core.Persistence.EntityConfigurations;

public class MfaRateLimitConfiguration : IEntityTypeConfiguration<MfaRateLimit>
{
    public void Configure(EntityTypeBuilder<MfaRateLimit> builder)
    {
        builder.ToTable("mfa_rate_limit");

        builder.HasKey(x => new { x.Scope, x.SubjectHash });

        builder.Property(x => x.Scope).HasMaxLength(32).IsRequired();
        builder.Property(x => x.SubjectHash).HasColumnType("char(64)").IsRequired();
        builder.Property(x => x.WindowStartedAt).IsRequired();
        builder.Property(x => x.Attempts).HasDefaultValue(0).IsRequired();
        builder.Property(x => x.BlockedUntil);
        builder.Property(x => x.ConsecutiveBlocks).HasDefaultValue(0).IsRequired();

        builder.HasIndex(x => x.WindowStartedAt);
    }
}
