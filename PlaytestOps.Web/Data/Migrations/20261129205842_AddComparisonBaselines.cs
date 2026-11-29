using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PlaytestOps.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddComparisonBaselines : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MachineSetupJson",
                table: "SoakRuns",
                type: "TEXT",
                nullable: true);

            // SQLite accepts a unique index as the parent key of a composite FK.
            // Adding it in place keeps the upgrade transactional and preserves the run table.
            migrationBuilder.CreateIndex(
                name: "AK_SoakRuns_Id_ProjectId_Scenario",
                table: "SoakRuns",
                columns: new[] { "Id", "ProjectId", "Scenario" },
                unique: true);

            migrationBuilder.CreateTable(
                name: "ComparisonBaselines",
                columns: table => new
                {
                    ProjectId = table.Column<string>(type: "TEXT", nullable: false),
                    Workload = table.Column<string>(type: "TEXT", nullable: false),
                    Scenario = table.Column<string>(type: "TEXT", nullable: false),
                    RunId = table.Column<string>(type: "TEXT", nullable: false),
                    SavedUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComparisonBaselines", x => new { x.ProjectId, x.Workload, x.Scenario });
                    table.CheckConstraint("CK_ComparisonBaselines_Workload", "Workload = 'Soak'");
                    table.ForeignKey(
                        name: "FK_ComparisonBaselines_SoakRuns_RunId_ProjectId_Scenario",
                        columns: x => new { x.RunId, x.ProjectId, x.Scenario },
                        principalTable: "SoakRuns",
                        principalColumns: new[] { "Id", "ProjectId", "Scenario" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ComparisonBaselines_RunId_ProjectId_Scenario",
                table: "ComparisonBaselines",
                columns: new[] { "RunId", "ProjectId", "Scenario" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ComparisonBaselines");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_SoakRuns_Id_ProjectId_Scenario",
                table: "SoakRuns");

            migrationBuilder.DropColumn(
                name: "MachineSetupJson",
                table: "SoakRuns");
        }
    }
}
