using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CFI.Workers.Migrations
{
    /// <inheritdoc />
    public partial class AddPairThresholds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "pair_thresholds",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Exchange = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Symbol = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    WhaleLowUsd = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    WhaleMediumUsd = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    WhaleCriticalUsd = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    SampleSize = table.Column<long>(type: "bigint", nullable: false),
                    WindowHours = table.Column<int>(type: "integer", nullable: false),
                    CalculatedAt = table.Column<DateTime>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pair_thresholds", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "ux_pair_thresholds_exchange_symbol",
                table: "pair_thresholds",
                columns: new[] { "Exchange", "Symbol" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pair_thresholds");
        }
    }
}
