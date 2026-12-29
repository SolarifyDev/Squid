using Squid.Core.Persistence.Entities.Publishing;

namespace Squid.Core.Persistence.EntityConfigurations;

public class PackageAdviceConfiguration : IEntityTypeConfiguration<PackageAdvice>
{
    public void Configure(EntityTypeBuilder<PackageAdvice> builder)
    {
        builder.ToTable("package_advice");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Status).HasConversion<string>();
        builder.Property(a => a.Proposals).HasColumnType("jsonb");
        builder.Property(a => a.Explanation).HasColumnType("jsonb");
        builder.Property(a => a.FilesRead).HasColumnType("jsonb");
    }
}
