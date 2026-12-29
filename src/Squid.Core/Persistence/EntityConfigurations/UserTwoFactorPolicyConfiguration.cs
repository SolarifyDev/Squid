using Squid.Core.Persistence.Entities.Account;

namespace Squid.Core.Persistence.EntityConfigurations;

public class UserTwoFactorPolicyConfiguration : IEntityTypeConfiguration<UserTwoFactorPolicy>
{
    public void Configure(EntityTypeBuilder<UserTwoFactorPolicy> builder)
    {
        builder.ToTable("user_two_factor_policy");

        builder.HasKey(x => x.UserAccountId);
        builder.Property(x => x.UserAccountId).ValueGeneratedNever();

        builder.Property(x => x.PolicyMode).HasMaxLength(16).IsRequired();

        builder.HasIndex(x => x.PolicyMode)
            .HasDatabaseName("ix_user_two_factor_policy_mode");

        builder.HasOne<UserAccount>()
            .WithOne()
            .HasForeignKey<UserTwoFactorPolicy>(x => x.UserAccountId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
