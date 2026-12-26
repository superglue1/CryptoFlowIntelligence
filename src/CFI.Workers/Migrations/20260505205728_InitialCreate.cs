using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CFI.Workers.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "events",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Exchange = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Symbol = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Type = table.Column<int>(type: "integer", nullable: false),
                    Severity = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Price = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    NotionalUsd = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    MetadataJson = table.Column<string>(type: "jsonb", nullable: false),
                    DetectedAt = table.Column<DateTime>(type: "timestamptz", nullable: false),
                    TriggerTradeId = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_events", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "trades",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Exchange = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Symbol = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ExternalTradeId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Price = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    Quantity = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    QuoteQuantity = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    Side = table.Column<int>(type: "integer", nullable: false),
                    ExecutedAt = table.Column<DateTime>(type: "timestamptz", nullable: false),
                    IngestedAt = table.Column<DateTime>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_trades", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_events_detected_at",
                table: "events",
                column: "DetectedAt");

            migrationBuilder.CreateIndex(
                name: "ix_events_symbol_detected_at",
                table: "events",
                columns: new[] { "Symbol", "DetectedAt" });

            migrationBuilder.CreateIndex(
                name: "ix_events_type_detected_at",
                table: "events",
                columns: new[] { "Type", "DetectedAt" });

            migrationBuilder.CreateIndex(
                name: "ix_trades_ingested_at",
                table: "trades",
                column: "IngestedAt");

            migrationBuilder.CreateIndex(
                name: "ix_trades_symbol_executed_at",
                table: "trades",
                columns: new[] { "Symbol", "ExecutedAt" });

            migrationBuilder.CreateIndex(
                name: "ux_trades_exchange_external_id",
                table: "trades",
                columns: new[] { "Exchange", "ExternalTradeId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "events");

            migrationBuilder.DropTable(
                name: "trades");
        }
    }
}
