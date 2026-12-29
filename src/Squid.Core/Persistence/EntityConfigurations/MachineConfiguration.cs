using Microsoft.EntityFrameworkCore.Metadata;
using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Persistence.EntityConfigurations;

public class MachineConfiguration: IEntityTypeConfiguration<Machine>
{
    public void Configure(EntityTypeBuilder<Machine> builder)
    {
        builder.ToTable("machine");

        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedOnAdd();
        builder.HasIndex(p => new { p.Name, p.SpaceId }).IsUnique();
        builder.Property(p => p.Endpoint).HasColumnType("jsonb");
        builder.Property(p => p.HealthStatus)
            .HasConversion<string>()
            .HasMaxLength(50)
            .IsRequired();
        builder.Property(p => p.HealthLastChecked);

        // H2 — runtime capability persistence (column added by
        // 20260523_add_machine_runtime_capabilities_persistence.sql). Nullable —
        // pre-existing machines have NULL until next health check populates them.
        builder.Property(p => p.RuntimeCapabilitiesJson).HasColumnType("jsonb");
        builder.Property(p => p.RuntimeCapabilitiesUpdatedAt);

        // Durable upgrade trace (column added by
        // 20260601_add_machine_last_upgrade_trace_persistence.sql). Mapped to
        // jsonb so Npgsql writes jsonb rather than text. Nullable — machines
        // with no observed terminal upgrade have NULL.
        builder.Property(p => p.LastUpgradeTraceJson).HasColumnType("jsonb");
        builder.Property(p => p.LastUpgradeTraceUpdatedAt);

        LeaveToTheirOwnWriters(builder);
    }

    // IMachineRuntimeCapabilitiesPersistence and IUpgradeTracePersistence write these with statements of their own while others hold the
    // machine they read before; a health check does so every time. Saving that machine must not put the older values back.
    private static void LeaveToTheirOwnWriters(EntityTypeBuilder<Machine> builder)
    {
        builder.Property(p => p.RuntimeCapabilitiesJson).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        builder.Property(p => p.RuntimeCapabilitiesUpdatedAt).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        builder.Property(p => p.LastUpgradeTraceJson).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        builder.Property(p => p.LastUpgradeTraceUpdatedAt).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
    }
}
