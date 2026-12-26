using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CFI.Workers.Migrations
{
    /// <inheritdoc />
    public partial class AddLuxAlgoSignals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "luxalgo_signals",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Symbol = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Tf = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    Indicator = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    EventType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    BarTime = table.Column<DateTime>(type: "timestamptz", nullable: false),
                    Price = table.Column<decimal>(type: "numeric(38,18)", nullable: false),
                    MetadataJson = table.Column<string>(type: "jsonb", nullable: false),
                    RawMessage = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    ReceivedAt = table.Column<DateTime>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_luxalgo_signals", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_luxalgo_signals_received_at",
                table: "luxalgo_signals",
                column: "ReceivedAt");

            migrationBuilder.CreateIndex(
                name: "ix_luxalgo_signals_symbol_tf_bartime",
                table: "luxalgo_signals",
                columns: new[] { "Symbol", "Tf", "BarTime" });

            migrationBuilder.CreateIndex(
                name: "ux_luxalgo_signals_dedupe",
                table: "luxalgo_signals",
                columns: new[] { "Symbol", "Tf", "Indicator", "EventType", "BarTime" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "luxalgo_signals");
        }
    }
}
