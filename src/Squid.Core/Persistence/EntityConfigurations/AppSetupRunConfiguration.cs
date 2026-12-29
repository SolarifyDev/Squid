using Squid.Core.Persistence.Entities.Apps;

namespace Squid.Core.Persistence.EntityConfigurations;

public class AppSetupRunConfiguration : IEntityTypeConfiguration<AppSetupRun>
{
    public void Configure(EntityTypeBuilder<AppSetupRun> builder)
    {
        builder.ToTable("app_setup_run");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Status).HasConversion<string>();
        builder.Property(r => r.Step).HasConversion<string>();
        builder.Property(r => r.Source).HasColumnType("jsonb");
    }
}

public class AppSetupAttemptConfiguration : IEntityTypeConfiguration<AppSetupAttempt>
{
    public void Configure(EntityTypeBuilder<AppSetupAttempt> builder)
    {
        builder.ToTable("app_setup_attempt");
        builder.HasKey(a => new { a.RunId, a.Number });
    }
}
