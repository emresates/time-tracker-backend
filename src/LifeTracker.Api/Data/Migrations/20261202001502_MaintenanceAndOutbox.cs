using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LifeTracker.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class MaintenanceAndOutbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CreatedAt",
                table: "SyncChanges",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "now()");
            // Existing changes have no timestamp; they count from the migration, so compaction reaches them 30 days later.
            // The application always sets CreatedAt, so the backfill default is dropped again.
            migrationBuilder.Sql("ALTER TABLE \"SyncChanges\" ALTER COLUMN \"CreatedAt\" DROP DEFAULT;");

            migrationBuilder.CreateTable(
                name: "AccountThrottles",
                columns: table => new
                {
                    Scope = table.Column<int>(type: "integer", nullable: false),
                    KeyHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    WindowStart = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Count = table.Column<int>(type: "integer", nullable: false),
                    LockedUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountThrottles", x => new { x.Scope, x.KeyHash });
                });

            migrationBuilder.CreateTable(
                name: "EmailOutbox",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Recipient = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    Purpose = table.Column<int>(type: "integer", nullable: false),
                    Body = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FailedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EmailOutbox", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SyncChanges_CreatedAt",
                table: "SyncChanges",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_SyncChanges_UserId_EntityType_EntityId_Cursor",
                table: "SyncChanges",
                columns: new[] { "UserId", "EntityType", "EntityId", "Cursor" });

            migrationBuilder.CreateIndex(
                name: "IX_AccountThrottles_ExpiresAt",
                table: "AccountThrottles",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_EmailOutbox_CreatedAt",
                table: "EmailOutbox",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_EmailOutbox_NextAttemptAt",
                table: "EmailOutbox",
                column: "NextAttemptAt",
                filter: "\"SentAt\" IS NULL AND \"FailedAt\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AccountThrottles");

            migrationBuilder.DropTable(
                name: "EmailOutbox");

            migrationBuilder.DropIndex(
                name: "IX_SyncChanges_CreatedAt",
                table: "SyncChanges");

            migrationBuilder.DropIndex(
                name: "IX_SyncChanges_UserId_EntityType_EntityId_Cursor",
                table: "SyncChanges");

            migrationBuilder.DropColumn(
                name: "CreatedAt",
                table: "SyncChanges");
        }
    }
}
