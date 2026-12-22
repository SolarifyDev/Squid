using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Constants;

namespace Squid.Core.Persistence.EntityConfigurations;

public class UserAccountMfaConfiguration : IEntityTypeConfiguration<UserAccountMfa>
{
    public void Configure(EntityTypeBuilder<UserAccountMfa> builder)
    {
        builder.ToTable("user_account_mfa");

        builder.HasKey(x => x.UserAccountId);
        builder.Property(x => x.UserAccountId).ValueGeneratedNever();

        builder.Property(x => x.FactorType).HasMaxLength(32).HasDefaultValue(MfaFactorTypes.Totp).IsRequired();
        builder.Property(x => x.SecretCiphertext);
        builder.Property(x => x.PendingSecretCiphertext);
        builder.Property(x => x.EnabledAt);
        builder.Property(x => x.LastAcceptedTimestep);
        builder.Property(x => x.UpdatedAt).IsRequired();

        builder.HasOne<UserAccount>()
            .WithOne()
            .HasForeignKey<UserAccountMfa>(x => x.UserAccountId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
