using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CFI.Workers.Migrations
{
    /// <inheritdoc />
    public partial class AddRemainingTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "hourly_summaries",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    HourBucket = table.Column<DateTime>(type: "timestamptz", nullable: false),
                    Exchange = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Symbol = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    BuyVolumeUsd = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    SellVolumeUsd = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    NetFlowUsd = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    TradeCount = table.Column<int>(type: "integer", nullable: false),
                    LastPrice = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    MaxPrice = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    MinPrice = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    CalculatedAt = table.Column<DateTime>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_hourly_summaries", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "imbalances",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Symbol = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Tf = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    Direction = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    Low = table.Column<decimal>(type: "numeric", nullable: false),
                    High = table.Column<decimal>(type: "numeric", nullable: false),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TestCount = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastEventAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    MitigatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_imbalances", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "order_blocks",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Symbol = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Tf = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    Direction = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    Low = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    High = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TestCount = table.Column<int>(type: "integer", nullable: false),
                    HoursInside = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamptz", nullable: false),
                    LastEventAt = table.Column<DateTime>(type: "timestamptz", nullable: false),
                    MitigatedAt = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    SourceSignalId = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_order_blocks", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "trade_recommendations",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TriggerSignalId = table.Column<long>(type: "bigint", nullable: false),
                    StrategyMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Symbol = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    TriggerTf = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    TriggerEventType = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Decision = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Direction = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    Grade = table.Column<string>(type: "character varying(4)", maxLength: 4, nullable: true),
                    Entry = table.Column<decimal>(type: "numeric(38,18)", nullable: true),
                    StopLoss = table.Column<decimal>(type: "numeric(38,18)", nullable: true),
                    Tp1 = table.Column<decimal>(type: "numeric(38,18)", nullable: true),
                    Tp2 = table.Column<decimal>(type: "numeric(38,18)", nullable: true),
                    TrailRule = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    TimeStopHours = table.Column<int>(type: "integer", nullable: true),
                    InvalidationRulesJson = table.Column<string>(type: "jsonb", nullable: false),
                    Reasoning = table.Column<string>(type: "text", nullable: false),
                    InputTokens = table.Column<int>(type: "integer", nullable: false),
                    OutputTokens = table.Column<int>(type: "integer", nullable: false),
                    CacheReadTokens = table.Column<int>(type: "integer", nullable: false),
                    CacheCreationTokens = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamptz", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ExitPrice = table.Column<decimal>(type: "numeric(38,18)", nullable: true),
                    PnlR = table.Column<decimal>(type: "numeric(10,4)", nullable: true),
                    ClosedAt = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    PercentClosed = table.Column<decimal>(type: "numeric(5,2)", nullable: false),
                    MaxFavorablePrice = table.Column<decimal>(type: "numeric(38,18)", nullable: true),
                    MaxAdversePrice = table.Column<decimal>(type: "numeric(38,18)", nullable: true),
                    IsReEvaluation = table.Column<bool>(type: "boolean", nullable: false),
                    ParentTradeId = table.Column<long>(type: "bigint", nullable: true),
                    HasBeenReEvaluated = table.Column<bool>(type: "boolean", nullable: false),
                    ReEvaluationScore = table.Column<int>(type: "integer", nullable: true),
                    PullbackZoneLow = table.Column<decimal>(type: "numeric", nullable: true),
                    PullbackZoneHigh = table.Column<decimal>(type: "numeric", nullable: true),
                    PullbackState = table.Column<string>(type: "text", nullable: false),
                    PullbackTouchedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ContextJson = table.Column<string>(type: "jsonb", nullable: true),
                    PromptVersion = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Tp1HitAt = table.Column<DateTime>(type: "timestamptz", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_trade_recommendations", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_hourly_summaries_symbol_bucket",
                table: "hourly_summaries",
                columns: new[] { "Symbol", "HourBucket" });

            migrationBuilder.CreateIndex(
                name: "ux_hourly_summaries_bucket_exchange_symbol",
                table: "hourly_summaries",
                columns: new[] { "HourBucket", "Exchange", "Symbol" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_imbalances_Symbol_Tf_State",
                table: "imbalances",
                columns: new[] { "Symbol", "Tf", "State" });

            migrationBuilder.CreateIndex(
                name: "ix_order_blocks_lookup",
                table: "order_blocks",
                columns: new[] { "Symbol", "Tf", "State", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "ix_trade_recommendations_parent",
                table: "trade_recommendations",
                column: "ParentTradeId");

            migrationBuilder.CreateIndex(
                name: "ix_trade_recommendations_reentry_watch",
                table: "trade_recommendations",
                columns: new[] { "StrategyMode", "HasBeenReEvaluated", "Decision" });

            migrationBuilder.CreateIndex(
                name: "ix_trade_recommendations_status",
                table: "trade_recommendations",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "ix_trade_recommendations_strategy_created",
                table: "trade_recommendations",
                columns: new[] { "StrategyMode", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "ix_trade_recommendations_trigger",
                table: "trade_recommendations",
                column: "TriggerSignalId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "hourly_summaries");

            migrationBuilder.DropTable(
                name: "imbalances");

            migrationBuilder.DropTable(
                name: "order_blocks");

            migrationBuilder.DropTable(
                name: "trade_recommendations");
        }
    }
}
