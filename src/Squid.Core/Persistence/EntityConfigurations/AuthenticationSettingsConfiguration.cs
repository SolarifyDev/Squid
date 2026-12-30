using Squid.Core.Persistence.Entities.Account;

namespace Squid.Core.Persistence.EntityConfigurations;

public class AuthenticationSettingsConfiguration : IEntityTypeConfiguration<AuthenticationSettings>
{
    public void Configure(EntityTypeBuilder<AuthenticationSettings> builder)
    {
        builder.ToTable("authentication_settings");

        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();

        builder.Property(s => s.RequireTwoFactor).HasDefaultValue(false).IsRequired().IsConcurrencyToken();
        builder.Property(s => s.TwoFactorPolicyVersion).HasDefaultValue(0L).IsRequired().IsConcurrencyToken();
        builder.Property(s => s.TwoFactorEnforcedAt);
    }
}
