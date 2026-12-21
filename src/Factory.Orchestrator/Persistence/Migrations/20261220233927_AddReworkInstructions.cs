using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Factory.Orchestrator.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReworkInstructions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Additive only: the cumulative rework_instructions.json for each run.
            migrationBuilder.AddColumn<string>(
                name: "ReworkJson",
                schema: "factory",
                table: "WorkflowRuns",
                type: "nvarchar(max)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Forward-only policy (see CLAUDE.md): factory migrations never DROP or TRUNCATE.
            throw new NotSupportedException("Factory migrations are forward-only; Down is intentionally not supported.");
        }
    }
}
