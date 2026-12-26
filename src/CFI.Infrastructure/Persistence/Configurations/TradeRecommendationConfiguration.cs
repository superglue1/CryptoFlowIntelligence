using CFI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CFI.Infrastructure.Persistence.Configurations;

public sealed class TradeRecommendationConfiguration : IEntityTypeConfiguration<TradeRecommendation>
{
    public void Configure(EntityTypeBuilder<TradeRecommendation> builder)
    {
        builder.ToTable("trade_recommendations");

        builder.HasKey(t => t.Id);

        builder.Property(t => t.StrategyMode).HasMaxLength(32).IsRequired();
        builder.Property(t => t.Symbol).HasMaxLength(20).IsRequired();
        builder.Property(t => t.TriggerTf).HasMaxLength(8).IsRequired();
        builder.Property(t => t.TriggerEventType).HasMaxLength(128).IsRequired();
        builder.Property(t => t.Decision).HasMaxLength(16).IsRequired();
        builder.Property(t => t.Direction).HasMaxLength(8);
        builder.Property(t => t.Grade).HasMaxLength(4);

        builder.Property(t => t.Entry).HasColumnType("numeric(38,18)");
        builder.Property(t => t.StopLoss).HasColumnType("numeric(38,18)");
        builder.Property(t => t.Tp1).HasColumnType("numeric(38,18)");
        builder.Property(t => t.Tp2).HasColumnType("numeric(38,18)");
        builder.Property(t => t.ExitPrice).HasColumnType("numeric(38,18)");
        builder.Property(t => t.PnlR).HasColumnType("numeric(10,4)");
        builder.Property(t => t.PercentClosed).HasColumnType("numeric(5,2)");

        // Post-trade analytics (MFE / MAE)
        builder.Property(t => t.MaxFavorablePrice).HasColumnType("numeric(38,18)");
        builder.Property(t => t.MaxAdversePrice).HasColumnType("numeric(38,18)");

        builder.Property(t => t.TrailRule).HasMaxLength(256);
        builder.Property(t => t.InvalidationRulesJson).HasColumnType("jsonb");
        builder.Property(t => t.Reasoning).HasColumnType("text");
        builder.Property(t => t.Status).HasMaxLength(32).IsRequired();

        builder.Property(t => t.CreatedAt).HasColumnType("timestamptz");
        builder.Property(t => t.ClosedAt).HasColumnType("timestamptz");

        // Replay / Prompt backtest (V2.4)
        builder.Property(t => t.ContextJson).HasColumnType("jsonb");
        builder.Property(t => t.PromptVersion).HasMaxLength(32);

        // Фикс ложного breakeven (V2.4)
        builder.Property(t => t.Tp1HitAt).HasColumnType("timestamptz");

        // Индекс для поиска открытых позиций (PositionWatcher)
        builder.HasIndex(t => t.Status)
            .HasDatabaseName("ix_trade_recommendations_status");

        // Индекс для группировки по стратегии (для отчётов)
        builder.HasIndex(t => new { t.StrategyMode, t.CreatedAt })
            .HasDatabaseName("ix_trade_recommendations_strategy_created");

        // Индекс для связи с триггером
        builder.HasIndex(t => t.TriggerSignalId)
            .HasDatabaseName("ix_trade_recommendations_trigger");

        // Re-Entry Watcher (V2.1, май 2026): индекс для быстрого поиска
        // открытых SKIP записей которые ждут re-evaluation
        builder.HasIndex(t => new { t.StrategyMode, t.HasBeenReEvaluated, t.Decision })
            .HasDatabaseName("ix_trade_recommendations_reentry_watch");

        // Self-reference на родителя
        builder.HasIndex(t => t.ParentTradeId)
            .HasDatabaseName("ix_trade_recommendations_parent");
    }
}
