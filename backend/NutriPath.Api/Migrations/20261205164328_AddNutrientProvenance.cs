using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NutriPath.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddNutrientProvenance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Additive and data-preserving. Existing foods keep every stored value (including zeros,
            // whose meaning can't be known after the fact) and are marked NutrientStatus = 'Legacy'.
            // Fibre/sugar/sodium only become NULLABLE; nothing is rewritten to NULL here.
            migrationBuilder.AlterColumn<Guid>(
                name: "FoodId",
                table: "MealItems",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<decimal>(
                name: "AddedSugarGramsSnapshot",
                table: "MealItems",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ConversionNote",
                table: "MealItems",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Kind",
                table: "MealItems",
                type: "character varying(12)",
                maxLength: 12,
                nullable: false,
                defaultValue: "Food");

            migrationBuilder.AddColumn<string>(
                name: "NameSnapshot",
                table: "MealItems",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NutrientStatusSnapshot",
                table: "MealItems",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "OriginalQuantity",
                table: "MealItems",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OriginalUnit",
                table: "MealItems",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "QuantityUnit",
                table: "MealItems",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "g");

            migrationBuilder.AddColumn<Guid>(
                name: "RecipeId",
                table: "MealItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RecipeVersion",
                table: "MealItems",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "SaturatedFatGramsSnapshot",
                table: "MealItems",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceSnapshot",
                table: "MealItems",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "TransFatGramsSnapshot",
                table: "MealItems",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UnknownNutrients",
                table: "MealItems",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "SugarGrams",
                table: "Foods",
                type: "numeric",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AlterColumn<decimal>(
                name: "SodiumMilligrams",
                table: "Foods",
                type: "numeric",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AlterColumn<decimal>(
                name: "FiberGrams",
                table: "Foods",
                type: "numeric",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AddColumn<decimal>(
                name: "AddedSugarGrams",
                table: "Foods",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Basis",
                table: "Foods",
                type: "character varying(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "Mass");

            migrationBuilder.AddColumn<decimal>(
                name: "DensityGramsPerMl",
                table: "Foods",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DensitySource",
                table: "Foods",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IngredientsText",
                table: "Foods",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MicronutrientsJson",
                table: "Foods",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NutrientStatus",
                table: "Foods",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Legacy");

            migrationBuilder.AddColumn<decimal>(
                name: "SaturatedFatGrams",
                table: "Foods",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SourceUpdatedAtUtc",
                table: "Foods",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceUrl",
                table: "Foods",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "TransFatGrams",
                table: "Foods",
                type: "numeric",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "FoodPortions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FoodId = table.Column<Guid>(type: "uuid", nullable: false),
                    Unit = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Label = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric", nullable: false),
                    Source = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FoodPortions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FoodPortions_Foods_FoodId",
                        column: x => x.FoodId,
                        principalTable: "Foods",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_FoodPortions_Users_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FoodPortions_CreatedByUserId",
                table: "FoodPortions",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_FoodPortions_FoodId_Unit",
                table: "FoodPortions",
                columns: new[] { "FoodId", "Unit" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Rolling back is lossy by necessity: the old schema can't represent "unknown", so unknown
            // values return to 0, and recipe meal items (no FoodId) can't be kept.
            migrationBuilder.Sql(@"UPDATE ""Foods"" SET ""FiberGrams"" = 0 WHERE ""FiberGrams"" IS NULL;");
            migrationBuilder.Sql(@"UPDATE ""Foods"" SET ""SugarGrams"" = 0 WHERE ""SugarGrams"" IS NULL;");
            migrationBuilder.Sql(@"UPDATE ""Foods"" SET ""SodiumMilligrams"" = 0 WHERE ""SodiumMilligrams"" IS NULL;");
            migrationBuilder.Sql(@"DELETE FROM ""MealItems"" WHERE ""FoodId"" IS NULL;");
            migrationBuilder.DropTable(
                name: "FoodPortions");

            migrationBuilder.DropColumn(
                name: "AddedSugarGramsSnapshot",
                table: "MealItems");

            migrationBuilder.DropColumn(
                name: "ConversionNote",
                table: "MealItems");

            migrationBuilder.DropColumn(
                name: "Kind",
                table: "MealItems");

            migrationBuilder.DropColumn(
                name: "NameSnapshot",
                table: "MealItems");

            migrationBuilder.DropColumn(
                name: "NutrientStatusSnapshot",
                table: "MealItems");

            migrationBuilder.DropColumn(
                name: "OriginalQuantity",
                table: "MealItems");

            migrationBuilder.DropColumn(
                name: "OriginalUnit",
                table: "MealItems");

            migrationBuilder.DropColumn(
                name: "QuantityUnit",
                table: "MealItems");

            migrationBuilder.DropColumn(
                name: "RecipeId",
                table: "MealItems");

            migrationBuilder.DropColumn(
                name: "RecipeVersion",
                table: "MealItems");

            migrationBuilder.DropColumn(
                name: "SaturatedFatGramsSnapshot",
                table: "MealItems");

            migrationBuilder.DropColumn(
                name: "SourceSnapshot",
                table: "MealItems");

            migrationBuilder.DropColumn(
                name: "TransFatGramsSnapshot",
                table: "MealItems");

            migrationBuilder.DropColumn(
                name: "UnknownNutrients",
                table: "MealItems");

            migrationBuilder.DropColumn(
                name: "AddedSugarGrams",
                table: "Foods");

            migrationBuilder.DropColumn(
                name: "Basis",
                table: "Foods");

            migrationBuilder.DropColumn(
                name: "DensityGramsPerMl",
                table: "Foods");

            migrationBuilder.DropColumn(
                name: "DensitySource",
                table: "Foods");

            migrationBuilder.DropColumn(
                name: "IngredientsText",
                table: "Foods");

            migrationBuilder.DropColumn(
                name: "MicronutrientsJson",
                table: "Foods");

            migrationBuilder.DropColumn(
                name: "NutrientStatus",
                table: "Foods");

            migrationBuilder.DropColumn(
                name: "SaturatedFatGrams",
                table: "Foods");

            migrationBuilder.DropColumn(
                name: "SourceUpdatedAtUtc",
                table: "Foods");

            migrationBuilder.DropColumn(
                name: "SourceUrl",
                table: "Foods");

            migrationBuilder.DropColumn(
                name: "TransFatGrams",
                table: "Foods");

            migrationBuilder.AlterColumn<Guid>(
                name: "FoodId",
                table: "MealItems",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "SugarGrams",
                table: "Foods",
                type: "numeric",
                nullable: false,
                defaultValue: 0m,
                oldClrType: typeof(decimal),
                oldType: "numeric",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "SodiumMilligrams",
                table: "Foods",
                type: "numeric",
                nullable: false,
                defaultValue: 0m,
                oldClrType: typeof(decimal),
                oldType: "numeric",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "FiberGrams",
                table: "Foods",
                type: "numeric",
                nullable: false,
                defaultValue: 0m,
                oldClrType: typeof(decimal),
                oldType: "numeric",
                oldNullable: true);
        }
    }
}
