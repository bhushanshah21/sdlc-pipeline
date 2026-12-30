using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Factory.Orchestrator.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRunPause : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Stop / Resume: a paused run stays in its stage and is not queued again until someone resumes it. New columns only.
            migrationBuilder.AddColumn<bool>(
                name: "IsPaused",
                schema: "factory",
                table: "WorkflowRuns",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "PauseReason",
                schema: "factory",
                table: "WorkflowRuns",
                type: "nvarchar(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PausedBy",
                schema: "factory",
                table: "WorkflowRuns",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PausedUtc",
                schema: "factory",
                table: "WorkflowRuns",
                type: "datetime2",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Factory migrations are forward-only (CLAUDE.md, safety rule 1): no DROP statements are ever generated.
            throw new NotSupportedException("AddRunPause is forward-only. Restore a backup instead of migrating down.");
        }
    }
}
