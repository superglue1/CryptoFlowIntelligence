using CFI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CFI.Infrastructure.Persistence.Configurations;

/// <summary>
/// EF Core mapping для order_blocks — материализованное состояние LuxAlgo блоков.
/// Запись: ~1-5 строк в день на symbol+tf. Чтение: активные блоки при каждом AI-вызове.
/// </summary>
public sealed class OrderBlockConfiguration : IEntityTypeConfiguration<OrderBlock>
{
    public void Configure(EntityTypeBuilder<OrderBlock> builder)
    {
        builder.ToTable("order_blocks");

        builder.HasKey(b => b.Id);

        builder.Property(b => b.Symbol).HasMaxLength(20).IsRequired();
        builder.Property(b => b.Tf).HasMaxLength(8).IsRequired();
        builder.Property(b => b.Direction).HasMaxLength(8).IsRequired();
        builder.Property(b => b.State).HasMaxLength(16).IsRequired();

        builder.Property(b => b.Low).HasColumnType("numeric(38,18)");
        builder.Property(b => b.High).HasColumnType("numeric(38,18)");

        builder.Property(b => b.CreatedAt).HasColumnType("timestamptz");
        builder.Property(b => b.LastEventAt).HasColumnType("timestamptz");
        builder.Property(b => b.MitigatedAt).HasColumnType("timestamptz");

        // Основной запрос: активные блоки по symbol+tf, свежие первыми
        builder.HasIndex(b => new { b.Symbol, b.Tf, b.State, b.CreatedAt })
            .HasDatabaseName("ix_order_blocks_lookup");
    }
}
