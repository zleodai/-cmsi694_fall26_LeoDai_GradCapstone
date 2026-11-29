using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PlaytestOps.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddSoakRuns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SoakRuns",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    RequestKey = table.Column<string>(type: "TEXT", nullable: false),
                    BuildId = table.Column<string>(type: "TEXT", nullable: false),
                    ProjectId = table.Column<string>(type: "TEXT", nullable: false),
                    Scenario = table.Column<string>(type: "TEXT", nullable: false),
                    GroupId = table.Column<string>(type: "TEXT", nullable: false),
                    PlayerCount = table.Column<int>(type: "INTEGER", nullable: false),
                    DurationMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    Seed = table.Column<int>(type: "INTEGER", nullable: false),
                    ThresholdsJson = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    StartedUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    FinishedUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ElapsedSeconds = table.Column<double>(type: "REAL", nullable: false),
                    State = table.Column<string>(type: "TEXT", nullable: false),
                    Verdict = table.Column<string>(type: "TEXT", nullable: false),
                    StopReason = table.Column<string>(type: "TEXT", nullable: false),
                    CleanupOutcome = table.Column<string>(type: "TEXT", nullable: false),
                    ReportJson = table.Column<string>(type: "TEXT", nullable: false),
                    AdmissionSlot = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SoakRuns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SoakEvents",
                columns: table => new
                {
                    RunId = table.Column<string>(type: "TEXT", nullable: false),
                    Sequence = table.Column<int>(type: "INTEGER", nullable: false),
                    PlayerIndex = table.Column<int>(type: "INTEGER", nullable: true),
                    Utc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ElapsedSeconds = table.Column<double>(type: "REAL", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    Message = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SoakEvents", x => new { x.RunId, x.Sequence });
                    table.ForeignKey(
                        name: "FK_SoakEvents_SoakRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "SoakRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SoakParticipants",
                columns: table => new
                {
                    RunId = table.Column<string>(type: "TEXT", nullable: false),
                    PlayerIndex = table.Column<int>(type: "INTEGER", nullable: false),
                    InstanceId = table.Column<string>(type: "TEXT", nullable: false),
                    Role = table.Column<string>(type: "TEXT", nullable: false),
                    ProcessId = table.Column<int>(type: "INTEGER", nullable: true),
                    ProcessStartedUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ReadyUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ExitedUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ExitCode = table.Column<int>(type: "INTEGER", nullable: true),
                    CleanupOutcome = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SoakParticipants", x => new { x.RunId, x.PlayerIndex });
                    table.ForeignKey(
                        name: "FK_SoakParticipants_SoakRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "SoakRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SoakSamples",
                columns: table => new
                {
                    RunId = table.Column<string>(type: "TEXT", nullable: false),
                    PlayerIndex = table.Column<int>(type: "INTEGER", nullable: false),
                    Sequence = table.Column<int>(type: "INTEGER", nullable: false),
                    Utc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ElapsedSeconds = table.Column<double>(type: "REAL", nullable: false),
                    PrivateBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    CpuPercent = table.Column<double>(type: "REAL", nullable: true),
                    GameRttMs = table.Column<double>(type: "REAL", nullable: true),
                    GameRttUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ActivityCycles = table.Column<long>(type: "INTEGER", nullable: true),
                    CheckpointHash = table.Column<long>(type: "INTEGER", nullable: true),
                    AcceptedInputs = table.Column<long>(type: "INTEGER", nullable: true),
                    AuthoritativeShots = table.Column<long>(type: "INTEGER", nullable: true),
                    Errors = table.Column<int>(type: "INTEGER", nullable: true),
                    Disconnects = table.Column<int>(type: "INTEGER", nullable: true),
                    DroppedEvents = table.Column<int>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SoakSamples", x => new { x.RunId, x.PlayerIndex, x.Sequence });
                    table.ForeignKey(
                        name: "FK_SoakSamples_SoakParticipants_RunId_PlayerIndex",
                        columns: x => new { x.RunId, x.PlayerIndex },
                        principalTable: "SoakParticipants",
                        principalColumns: new[] { "RunId", "PlayerIndex" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SoakRuns_AdmissionSlot",
                table: "SoakRuns",
                column: "AdmissionSlot",
                unique: true,
                filter: "State IN ('Starting','Running','Finalizing','CleaningUp')");

            migrationBuilder.CreateIndex(
                name: "IX_SoakRuns_CreatedUtc",
                table: "SoakRuns",
                column: "CreatedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_SoakRuns_RequestKey",
                table: "SoakRuns",
                column: "RequestKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SoakEvents");

            migrationBuilder.DropTable(
                name: "SoakSamples");

            migrationBuilder.DropTable(
                name: "SoakParticipants");

            migrationBuilder.DropTable(
                name: "SoakRuns");
        }
    }
}
