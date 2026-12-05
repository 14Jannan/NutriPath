using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NutriPath.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddAiTaskToRequestMetrics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Every request recorded before this column existed was a chat request.
            migrationBuilder.AddColumn<string>(
                name: "Task",
                table: "AiRequestMetrics",
                type: "character varying(40)",
                maxLength: 40,
                nullable: false,
                defaultValue: "chat");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Task",
                table: "AiRequestMetrics");
        }
    }
}
