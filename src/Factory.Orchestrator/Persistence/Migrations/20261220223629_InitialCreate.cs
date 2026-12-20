using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Factory.Orchestrator.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "factory");

            migrationBuilder.CreateTable(
                name: "WorkflowRuns",
                schema: "factory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ItemId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ItemTitle = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    ItemType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    ItemPriority = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    Source = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    SourceReference = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true),
                    Stage = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    FailedAtStage = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    IsExecuting = table.Column<bool>(type: "bit", nullable: false),
                    DevAttempts = table.Column<int>(type: "int", nullable: false),
                    ReviewCycles = table.Column<int>(type: "int", nullable: false),
                    PlanRevisions = table.Column<int>(type: "int", nullable: false),
                    PendingFeedback = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    LastError = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    LastErrorStackTrace = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    IntakeJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    PlanJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    DevResultJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    QaReportJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ReviewJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    TotalInputTokens = table.Column<long>(type: "bigint", nullable: false),
                    TotalOutputTokens = table.Column<long>(type: "bigint", nullable: false),
                    TotalCostUsd = table.Column<decimal>(type: "decimal(18,6)", precision: 18, scale: 6, nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CompletedUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedBy = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ConcurrencyStamp = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkflowRuns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WorkflowStepLogs",
                schema: "factory",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Sequence = table.Column<int>(type: "int", nullable: false),
                    Stage = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Outcome = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    AgentName = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Actor = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    Attempt = table.Column<int>(type: "int", nullable: false),
                    Message = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    InputText = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    OutputJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    RawOutput = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ValidationErrors = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ErrorMessage = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    StackTrace = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ExitCode = table.Column<int>(type: "int", nullable: true),
                    DurationMs = table.Column<long>(type: "bigint", nullable: false),
                    InputTokens = table.Column<long>(type: "bigint", nullable: false),
                    OutputTokens = table.Column<long>(type: "bigint", nullable: false),
                    CacheReadTokens = table.Column<long>(type: "bigint", nullable: false),
                    CacheCreationTokens = table.Column<long>(type: "bigint", nullable: false),
                    CostUsd = table.Column<decimal>(type: "decimal(18,6)", precision: 18, scale: 6, nullable: true),
                    AgentSessionId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    StartedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CompletedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkflowStepLogs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WorkflowStepLogs_WorkflowRuns_RunId",
                        column: x => x.RunId,
                        principalSchema: "factory",
                        principalTable: "WorkflowRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowRuns_ItemId",
                schema: "factory",
                table: "WorkflowRuns",
                column: "ItemId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowRuns_Stage",
                schema: "factory",
                table: "WorkflowRuns",
                column: "Stage");

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowRuns_UpdatedUtc",
                schema: "factory",
                table: "WorkflowRuns",
                column: "UpdatedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowStepLogs_RunId_Sequence",
                schema: "factory",
                table: "WorkflowStepLogs",
                columns: new[] { "RunId", "Sequence" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Forward-only policy (see CLAUDE.md): factory migrations never DROP or TRUNCATE.
            // Roll back by restoring a backup or adding a new, additive migration.
            throw new NotSupportedException("Factory migrations are forward-only; Down is intentionally not supported.");
        }
    }
}
