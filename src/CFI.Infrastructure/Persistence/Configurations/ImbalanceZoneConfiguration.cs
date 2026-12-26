using CFI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CFI.Infrastructure.Persistence.Configurations;

public sealed class ImbalanceZoneConfiguration : IEntityTypeConfiguration<ImbalanceZone>
{
    public void Configure(EntityTypeBuilder<ImbalanceZone> builder)
    {
        builder.ToTable("imbalances");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Symbol).HasMaxLength(20).IsRequired();
        builder.Property(x => x.Tf).HasMaxLength(8).IsRequired();
        builder.Property(x => x.Direction).HasMaxLength(8).IsRequired();
        builder.Property(x => x.State).HasMaxLength(16).IsRequired();

        // Основной паттерн чтения: живые зоны символа на наборе ТФ.
        builder.HasIndex(x => new { x.Symbol, x.Tf, x.State });
    }
}
