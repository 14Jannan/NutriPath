using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NutriPath.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddTokenBudgetMetrics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BudgetActions",
                table: "AiRequestMetrics",
                type: "character varying(400)",
                maxLength: 400,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "BudgetOverflow",
                table: "AiRequestMetrics",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "BudgetTokens",
                table: "AiRequestMetrics",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "EstimatedInputTokens",
                table: "AiRequestMetrics",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ExtraTokens",
                table: "AiRequestMetrics",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "HistoryTokens",
                table: "AiRequestMetrics",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "InputBudgetTokens",
                table: "AiRequestMetrics",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "KnowledgeTokens",
                table: "AiRequestMetrics",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ModelCalls",
                table: "AiRequestMetrics",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "QuestionTokens",
                table: "AiRequestMetrics",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReasoningTokens",
                table: "AiRequestMetrics",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "StructuredTokens",
                table: "AiRequestMetrics",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SystemPromptTokens",
                table: "AiRequestMetrics",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TokenCounting",
                table: "AiRequestMetrics",
                type: "character varying(12)",
                maxLength: 12,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ToolTokens",
                table: "AiRequestMetrics",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BudgetActions",
                table: "AiRequestMetrics");

            migrationBuilder.DropColumn(
                name: "BudgetOverflow",
                table: "AiRequestMetrics");

            migrationBuilder.DropColumn(
                name: "BudgetTokens",
                table: "AiRequestMetrics");

            migrationBuilder.DropColumn(
                name: "EstimatedInputTokens",
                table: "AiRequestMetrics");

            migrationBuilder.DropColumn(
                name: "ExtraTokens",
                table: "AiRequestMetrics");

            migrationBuilder.DropColumn(
                name: "HistoryTokens",
                table: "AiRequestMetrics");

            migrationBuilder.DropColumn(
                name: "InputBudgetTokens",
                table: "AiRequestMetrics");

            migrationBuilder.DropColumn(
                name: "KnowledgeTokens",
                table: "AiRequestMetrics");

            migrationBuilder.DropColumn(
                name: "ModelCalls",
                table: "AiRequestMetrics");

            migrationBuilder.DropColumn(
                name: "QuestionTokens",
                table: "AiRequestMetrics");

            migrationBuilder.DropColumn(
                name: "ReasoningTokens",
                table: "AiRequestMetrics");

            migrationBuilder.DropColumn(
                name: "StructuredTokens",
                table: "AiRequestMetrics");

            migrationBuilder.DropColumn(
                name: "SystemPromptTokens",
                table: "AiRequestMetrics");

            migrationBuilder.DropColumn(
                name: "TokenCounting",
                table: "AiRequestMetrics");

            migrationBuilder.DropColumn(
                name: "ToolTokens",
                table: "AiRequestMetrics");
        }
    }
}
