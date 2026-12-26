using CFI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CFI.Infrastructure.Persistence.Configurations;

/// <summary>
/// EF Core mapping для HourlySummary.
/// Уникальность по (HourBucket, Exchange, Symbol) защищает от повторных вставок.
/// </summary>
public sealed class HourlySummaryConfiguration : IEntityTypeConfiguration<HourlySummary>
{
    public void Configure(EntityTypeBuilder<HourlySummary> builder)
    {
        builder.ToTable("hourly_summaries");

        builder.HasKey(h => h.Id);

        builder.Property(h => h.Exchange)
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(h => h.Symbol)
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(h => h.HourBucket)
            .HasColumnType("timestamptz");

        builder.Property(h => h.CalculatedAt)
            .HasColumnType("timestamptz");

        builder.Property(h => h.BuyVolumeUsd).HasColumnType("numeric(38,18)");
        builder.Property(h => h.SellVolumeUsd).HasColumnType("numeric(38,18)");
        builder.Property(h => h.NetFlowUsd).HasColumnType("numeric(38,18)");
        builder.Property(h => h.LastPrice).HasColumnType("numeric(38,18)");
        builder.Property(h => h.MaxPrice).HasColumnType("numeric(38,18)");
        builder.Property(h => h.MinPrice).HasColumnType("numeric(38,18)");

        // Уникальность: одна сводка на час+exchange+symbol
        builder.HasIndex(h => new { h.HourBucket, h.Exchange, h.Symbol })
            .IsUnique()
            .HasDatabaseName("ux_hourly_summaries_bucket_exchange_symbol");

        // Запросы фильтруют по symbol + range времени → индекс на эту пару
        builder.HasIndex(h => new { h.Symbol, h.HourBucket })
            .HasDatabaseName("ix_hourly_summaries_symbol_bucket");
    }
}
