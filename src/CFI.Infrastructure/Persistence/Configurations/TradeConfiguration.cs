using CFI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CFI.Infrastructure.Persistence.Configurations;

/// <summary>
/// EF Core mapping for the Trade entity.
/// Defines column types, constraints, and indexes optimized for time-series read patterns.
/// </summary>
public sealed class TradeConfiguration : IEntityTypeConfiguration<Trade>
{
    public void Configure(EntityTypeBuilder<Trade> builder)
    {
        builder.ToTable("trades");

        builder.HasKey(t => t.Id);

        // Exchange names are short identifiers like "binance", "coinbase"
        builder.Property(t => t.Exchange)
            .HasMaxLength(32)
            .IsRequired();

        // Symbol like "BTCUSDT" — never longer than 20 chars on real exchanges
        builder.Property(t => t.Symbol)
            .HasMaxLength(20)
            .IsRequired();

        // Trade ID from the exchange — string for portability
        builder.Property(t => t.ExternalTradeId)
            .HasMaxLength(64)
            .IsRequired();

        // numeric(38,18) gives us 20 digits before decimal, 18 after — enough for any crypto price/qty
        builder.Property(t => t.Price)
            .HasColumnType("numeric(38,18)");

        builder.Property(t => t.Quantity)
            .HasColumnType("numeric(38,18)");

        builder.Property(t => t.QuoteQuantity)
            .HasColumnType("numeric(38,18)");

        // Stored as int in DB — small enum, no need for a separate lookup table
        builder.Property(t => t.Side)
            .HasConversion<int>();

        // PostgreSQL: timestamp with time zone (recommended over plain timestamp)
        builder.Property(t => t.ExecutedAt)
            .HasColumnType("timestamptz");

        builder.Property(t => t.IngestedAt)
            .HasColumnType("timestamptz");

        // Composite index for the most common query pattern:
        // "give me trades for SYMBOL X in time range Y..Z"
        builder.HasIndex(t => new { t.Symbol, t.ExecutedAt })
            .HasDatabaseName("ix_trades_symbol_executed_at");

        // Index by ingestion time — useful for monitoring how fresh the latest data is
        builder.HasIndex(t => t.IngestedAt)
            .HasDatabaseName("ix_trades_ingested_at");

        // Uniqueness constraint: same exchange + same external trade ID = same trade
        // Protects us from duplicate inserts if Binance retransmits a message after reconnect
        builder.HasIndex(t => new { t.Exchange, t.ExternalTradeId })
            .IsUnique()
            .HasDatabaseName("ux_trades_exchange_external_id");
    }
}