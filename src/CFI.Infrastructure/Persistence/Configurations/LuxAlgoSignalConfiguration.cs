using CFI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CFI.Infrastructure.Persistence.Configurations;

/// <summary>
/// EF Core mapping for LuxAlgoSignal — TradingView webhook events.
/// Throughput: maybe 50-200 rows per day per symbol on busy markets.
/// Query patterns: latest events for symbol+tf, recent events of specific type.
/// </summary>
public sealed class LuxAlgoSignalConfiguration : IEntityTypeConfiguration<LuxAlgoSignal>
{
    public void Configure(EntityTypeBuilder<LuxAlgoSignal> builder)
    {
        builder.ToTable("luxalgo_signals");

        builder.HasKey(s => s.Id);

        builder.Property(s => s.Symbol)
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(s => s.Tf)
            .HasMaxLength(8)
            .IsRequired();

        builder.Property(s => s.Indicator)
            .HasMaxLength(8)
            .IsRequired();

        builder.Property(s => s.EventType)
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(s => s.Price)
            .HasColumnType("numeric(38,18)");

        // jsonb for flexible metadata — different event types carry different fields
        builder.Property(s => s.MetadataJson)
            .HasColumnType("jsonb")
            .IsRequired();

        builder.Property(s => s.RawMessage)
            .HasMaxLength(512);

        builder.Property(s => s.BarTime)
            .HasColumnType("timestamptz");

        builder.Property(s => s.ReceivedAt)
            .HasColumnType("timestamptz");

        // CRITICAL: unique constraint for deduplication.
        // TradingView duplicates alerts on reload / network blips — we must reject the second one.
        // The same event on the same bar is uniquely identified by these 5 fields.
        builder.HasIndex(s => new { s.Symbol, s.Tf, s.Indicator, s.EventType, s.BarTime })
            .IsUnique()
            .HasDatabaseName("ux_luxalgo_signals_dedupe");

        // Most common query: "latest signals for BTCUSDT.P on 1h, ordered by bar time"
        builder.HasIndex(s => new { s.Symbol, s.Tf, s.BarTime })
            .HasDatabaseName("ix_luxalgo_signals_symbol_tf_bartime");

        // Supports "find most recent X event across all symbols" — useful for monitoring
        builder.HasIndex(s => s.ReceivedAt)
            .HasDatabaseName("ix_luxalgo_signals_received_at");
    }
}
