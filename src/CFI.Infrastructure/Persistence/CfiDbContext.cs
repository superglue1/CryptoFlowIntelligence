using CFI.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace CFI.Infrastructure.Persistence;

public sealed class CfiDbContext : DbContext
{
    public CfiDbContext(DbContextOptions<CfiDbContext> options) : base(options) { }

    public DbSet<Trade> Trades => Set<Trade>();
    public DbSet<MarketEvent> Events => Set<MarketEvent>();
    public DbSet<PairThresholds> PairThresholds => Set<PairThresholds>();
    public DbSet<LuxAlgoSignal> LuxAlgoSignals => Set<LuxAlgoSignal>();
    public DbSet<HourlySummary> HourlySummaries => Set<HourlySummary>();
    public DbSet<TradeRecommendation> TradeRecommendations => Set<TradeRecommendation>();
    public DbSet<OrderBlock> OrderBlocks => Set<OrderBlock>();
    public DbSet<ImbalanceZone> Imbalances => Set<ImbalanceZone>(); // v3.5

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(CfiDbContext).Assembly);
    }
}
