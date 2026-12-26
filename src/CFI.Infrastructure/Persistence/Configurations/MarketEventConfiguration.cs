using CFI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CFI.Infrastructure.Persistence.Configurations;

/// <summary>
/// EF Core mapping for the MarketEvent entity.
/// Lower row volume than Trade, but rich filtering needed (by type, severity, symbol).
/// </summary>
public sealed class MarketEventConfiguration : IEntityTypeConfiguration<MarketEvent>
{
    public void Configure(EntityTypeBuilder<MarketEvent> builder)
    {
        builder.ToTable("events");

        builder.HasKey(e => e.Id);

        builder.Property(e => e.Exchange)
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(e => e.Symbol)
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(e => e.Title)
            .HasMaxLength(256)
            .IsRequired();

        builder.Property(e => e.Type).HasConversion<int>();
        builder.Property(e => e.Severity).HasConversion<int>();

        builder.Property(e => e.Price)
            .HasColumnType("numeric(38,18)");

        builder.Property(e => e.NotionalUsd)
            .HasColumnType("numeric(38,18)");

        // jsonb is the right Postgres type for flexible structured metadata —
        // supports indexing on inner keys, native operators, and is more efficient than json
        builder.Property(e => e.MetadataJson)
            .HasColumnType("jsonb")
            .IsRequired();

        builder.Property(e => e.DetectedAt)
            .HasColumnType("timestamptz");

        // Most common UI query: "show me recent events for SYMBOL X, optionally filtered by type"
        builder.HasIndex(e => new { e.Symbol, e.DetectedAt })
            .HasDatabaseName("ix_events_symbol_detected_at");

        builder.HasIndex(e => new { e.Type, e.DetectedAt })
            .HasDatabaseName("ix_events_type_detected_at");

        builder.HasIndex(e => e.DetectedAt)
            .HasDatabaseName("ix_events_detected_at");
    }
}