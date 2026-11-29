using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PlaytestOps.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddSoakTimeline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "GpuPercent",
                table: "SoakSamples",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "WorkingSetBytes",
                table: "SoakSamples",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "GraphicsEnabled",
                table: "SoakRuns",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "SoakPlayerLogs",
                columns: table => new
                {
                    RunId = table.Column<string>(type: "TEXT", nullable: false),
                    Sequence = table.Column<int>(type: "INTEGER", nullable: false),
                    PlayerIndex = table.Column<int>(type: "INTEGER", nullable: false),
                    Utc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    PlayerTimestamp = table.Column<bool>(type: "INTEGER", nullable: false),
                    Level = table.Column<string>(type: "TEXT", nullable: false),
                    Message = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SoakPlayerLogs", x => new { x.RunId, x.Sequence });
                    table.ForeignKey(
                        name: "FK_SoakPlayerLogs_SoakRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "SoakRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SoakPlayerLogs_RunId_Utc_Sequence",
                table: "SoakPlayerLogs",
                columns: new[] { "RunId", "Utc", "Sequence" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SoakPlayerLogs");

            migrationBuilder.DropColumn(
                name: "GpuPercent",
                table: "SoakSamples");

            migrationBuilder.DropColumn(
                name: "WorkingSetBytes",
                table: "SoakSamples");

            migrationBuilder.DropColumn(
                name: "GraphicsEnabled",
                table: "SoakRuns");
        }
    }
}
