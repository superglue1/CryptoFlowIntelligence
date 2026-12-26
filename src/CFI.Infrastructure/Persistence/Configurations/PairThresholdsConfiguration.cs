using CFI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CFI.Infrastructure.Persistence.Configurations;

/// <summary>
/// EF Core mapping for PairThresholds.
/// Small lookup table — one row per pair — read often, updated rarely.
/// </summary>
public sealed class PairThresholdsConfiguration : IEntityTypeConfiguration<PairThresholds>
{
    public void Configure(EntityTypeBuilder<PairThresholds> builder)
    {
        builder.ToTable("pair_thresholds");

        builder.HasKey(t => t.Id);

        builder.Property(t => t.Exchange)
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(t => t.Symbol)
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(t => t.WhaleLowUsd).HasColumnType("numeric(38,18)");
        builder.Property(t => t.WhaleMediumUsd).HasColumnType("numeric(38,18)");
        builder.Property(t => t.WhaleCriticalUsd).HasColumnType("numeric(38,18)");

        builder.Property(t => t.CalculatedAt)
            .HasColumnType("timestamptz");

        // Unique per (exchange, symbol) — we maintain one row per pair via UPSERT
        builder.HasIndex(t => new { t.Exchange, t.Symbol })
            .IsUnique()
            .HasDatabaseName("ux_pair_thresholds_exchange_symbol");
    }
}