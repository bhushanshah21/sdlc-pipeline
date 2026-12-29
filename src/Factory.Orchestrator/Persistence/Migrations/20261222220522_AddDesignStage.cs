using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Factory.Orchestrator.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDesignStage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The Design stage (UI work): new columns only. Stage values Designing and AwaitingDesignApproval are stored as text.
            migrationBuilder.AddColumn<int>(
                name: "DesignAttempts",
                schema: "factory",
                table: "WorkflowRuns",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "DesignCheckJson",
                schema: "factory",
                table: "WorkflowRuns",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DesignJson",
                schema: "factory",
                table: "WorkflowRuns",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DesignRevisions",
                schema: "factory",
                table: "WorkflowRuns",
                type: "int",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Factory migrations are forward-only (CLAUDE.md, safety rule 1): no DROP statements are ever generated.
            throw new NotSupportedException("AddDesignStage is forward-only. Restore a backup instead of migrating down.");
        }
    }
}
