using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LifeTracker.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class PomodoroSessionsAndAnalytics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PomodoroSessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProjectTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    CategoryId = table.Column<Guid>(type: "uuid", nullable: true),
                    Description = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FocusSeconds = table.Column<long>(type: "bigint", nullable: false),
                    BreakSeconds = table.Column<long>(type: "bigint", nullable: false),
                    CompletedRounds = table.Column<int>(type: "integer", nullable: false),
                    InterruptedRounds = table.Column<int>(type: "integer", nullable: false),
                    FocusMinutes = table.Column<int>(type: "integer", nullable: false),
                    ShortBreakMinutes = table.Column<int>(type: "integer", nullable: false),
                    LongBreakMinutes = table.Column<int>(type: "integer", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PomodoroSessions", x => x.Id);
                    table.UniqueConstraint("AK_PomodoroSessions_UserId_Id", x => new { x.UserId, x.Id });
                    table.CheckConstraint("CK_PomodoroSessions_Interval", "\"EndedAt\" > \"StartedAt\" AND \"EndedAt\" - \"StartedAt\" <= interval '7 days' AND \"FocusSeconds\" BETWEEN 0 AND 604800 AND \"BreakSeconds\" BETWEEN 0 AND 604800 AND \"FocusSeconds\" + \"BreakSeconds\" <= extract(epoch from (\"EndedAt\" - \"StartedAt\")) + 60");
                    table.CheckConstraint("CK_PomodoroSessions_Rounds", "\"CompletedRounds\" BETWEEN 0 AND 1000 AND \"InterruptedRounds\" BETWEEN 0 AND 1000");
                    table.CheckConstraint("CK_PomodoroSessions_Settings", "\"FocusMinutes\" BETWEEN 1 AND 180 AND \"ShortBreakMinutes\" BETWEEN 1 AND 60 AND \"LongBreakMinutes\" BETWEEN 1 AND 120");
                    table.ForeignKey(
                        name: "FK_PomodoroSessions_Categories_UserId_CategoryId",
                        columns: x => new { x.UserId, x.CategoryId },
                        principalTable: "Categories",
                        principalColumns: new[] { "UserId", "Id" });
                    table.ForeignKey(
                        name: "FK_PomodoroSessions_Projects_UserId_ProjectId",
                        columns: x => new { x.UserId, x.ProjectId },
                        principalTable: "Projects",
                        principalColumns: new[] { "UserId", "Id" });
                    table.ForeignKey(
                        name: "FK_PomodoroSessions_Tasks_UserId_ProjectId_ProjectTaskId",
                        columns: x => new { x.UserId, x.ProjectId, x.ProjectTaskId },
                        principalTable: "Tasks",
                        principalColumns: new[] { "UserId", "ProjectId", "Id" });
                    table.ForeignKey(
                        name: "FK_PomodoroSessions_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PomodoroSessions_UserId_CategoryId",
                table: "PomodoroSessions",
                columns: new[] { "UserId", "CategoryId" });

            migrationBuilder.CreateIndex(
                name: "IX_PomodoroSessions_UserId_ProjectId_ProjectTaskId",
                table: "PomodoroSessions",
                columns: new[] { "UserId", "ProjectId", "ProjectTaskId" });

            migrationBuilder.CreateIndex(
                name: "IX_PomodoroSessions_UserId_StartedAt",
                table: "PomodoroSessions",
                columns: new[] { "UserId", "StartedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PomodoroSessions");
        }
    }
}
