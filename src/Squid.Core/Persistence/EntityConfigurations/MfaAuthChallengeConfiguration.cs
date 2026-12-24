using Squid.Core.Persistence.Entities.Account;

namespace Squid.Core.Persistence.EntityConfigurations;

public class MfaAuthChallengeConfiguration : IEntityTypeConfiguration<MfaAuthChallenge>
{
    public void Configure(EntityTypeBuilder<MfaAuthChallenge> builder)
    {
        builder.ToTable("mfa_auth_challenge");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();

        builder.Property(x => x.UserAccountId).IsRequired();
        builder.Property(x => x.TokenHash).HasColumnType("char(64)").IsRequired();
        builder.Property(x => x.Purpose).HasMaxLength(32).IsRequired();
        builder.Property(x => x.ExpiresAt).IsRequired();
        builder.Property(x => x.FailedAttempts).HasDefaultValue(0).IsRequired();
        builder.Property(x => x.ConsumedAt);
        builder.Property(x => x.CreatedAt).IsRequired();

        builder.HasIndex(x => x.TokenHash).IsUnique();
        builder.HasIndex(x => x.UserAccountId)
            .HasDatabaseName("ix_mfa_auth_challenge_user_active")
            .HasFilter("consumed_at IS NULL");
        builder.HasIndex(x => x.ExpiresAt);
        builder.HasIndex(x => x.ConsumedAt)
            .HasDatabaseName("ix_mfa_auth_challenge_consumed_at")
            .HasFilter("consumed_at IS NOT NULL");

        builder.HasOne<UserAccount>()
            .WithMany()
            .HasForeignKey(x => x.UserAccountId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
