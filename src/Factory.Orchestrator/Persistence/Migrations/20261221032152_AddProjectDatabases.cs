using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Factory.Orchestrator.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddProjectDatabases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Existing projects were installed with the SQL Server rules, so they keep them (ProjectDatabases.SqlServer = 1).
            migrationBuilder.AddColumn<int>(
                name: "Databases",
                schema: "factory",
                table: "Projects",
                type: "int",
                nullable: false,
                defaultValue: 1);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Factory migrations are forward-only (CLAUDE.md, safety rule 1): no DROP statements are ever generated.
            throw new NotSupportedException("AddProjectDatabases is forward-only. Restore a backup instead of migrating down.");
        }
    }
}
