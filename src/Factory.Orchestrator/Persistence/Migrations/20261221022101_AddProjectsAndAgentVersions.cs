using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Factory.Orchestrator.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddProjectsAndAgentVersions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AgentSha256",
                schema: "factory",
                table: "WorkflowStepLogs",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AgentVersion",
                schema: "factory",
                table: "WorkflowStepLogs",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AgentVersionsJson",
                schema: "factory",
                table: "WorkflowRuns",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FactoryVersion",
                schema: "factory",
                table: "WorkflowRuns",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ProjectId",
                schema: "factory",
                table: "WorkflowRuns",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PullRequestError",
                schema: "factory",
                table: "WorkflowRuns",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PullRequestNumber",
                schema: "factory",
                table: "WorkflowRuns",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PullRequestUpdatedUtc",
                schema: "factory",
                table: "WorkflowRuns",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PullRequestUrl",
                schema: "factory",
                table: "WorkflowRuns",
                type: "nvarchar(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Projects",
                schema: "factory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Key = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    LocalPath = table.Column<string>(type: "nvarchar(1024)", maxLength: 1024, nullable: false),
                    GitHubRepository = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    GitRemoteName = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    DefaultBranch = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    OpenPullRequests = table.Column<bool>(type: "bit", nullable: false),
                    DraftPullRequests = table.Column<bool>(type: "bit", nullable: false),
                    IncludeSharedLessons = table.Column<bool>(type: "bit", nullable: false),
                    BuildCommands = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    QaAppProject = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true),
                    InstalledFactoryVersion = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    LastInstalledUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    IsArchived = table.Column<bool>(type: "bit", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedBy = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Projects", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowRuns_ProjectId_ItemId",
                schema: "factory",
                table: "WorkflowRuns",
                columns: new[] { "ProjectId", "ItemId" });

            migrationBuilder.CreateIndex(
                name: "IX_Projects_Key",
                schema: "factory",
                table: "Projects",
                column: "Key",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_WorkflowRuns_Projects_ProjectId",
                schema: "factory",
                table: "WorkflowRuns",
                column: "ProjectId",
                principalSchema: "factory",
                principalTable: "Projects",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Factory migrations are forward-only (CLAUDE.md, safety rule 1): no DROP statements are ever generated.
            throw new NotSupportedException("AddProjectsAndAgentVersions is forward-only. Restore a backup instead of migrating down.");
        }
    }
}
