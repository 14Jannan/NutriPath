using NutriPath.Api.Services;

namespace NutriPath.Api.DTOs;

/// <param name="FoodId">The confirmed catalogue food. Null leaves the ingredient unmatched (its nutrients unknown).</param>
/// <param name="Unit">g, kg, ml, l, tsp, tbsp, cup, piece, slice or serving.</param>
/// <param name="State">raw, cooked or unknown: how the ingredient was weighed.</param>
/// <param name="MeasuredQuantity">What it actually weighed or measured, when the unit can't be converted otherwise.</param>
public record RecipeIngredientInput(
    Guid? FoodId, string Name, decimal Quantity, string Unit, string? State = null,
    decimal? MeasuredQuantity = null, string? MeasuredUnit = null, string? Note = null);

/// <param name="ExpectedVersion">Required when updating: the version being edited, so concurrent edits are detected.</param>
public record RecipeInput(
    string Name, decimal Servings, List<RecipeIngredientInput> Ingredients,
    decimal? FinalCookedWeightGrams = null, string? Description = null, string? ImageUrl = null,
    string? Category = null, string? PreparationMethod = null, List<string>? DietaryTags = null,
    string? Source = null, int? ExpectedVersion = null);

/// <param name="Value">The amount, rounded for display; null when some ingredient doesn't report it.</param>
/// <param name="KnownValue">The sum of the ingredients that do report it (a minimum when incomplete).</param>
/// <param name="MissingFrom">How many ingredients don't report it.</param>
public record NutrientValueDto(string Key, string Label, string Unit, decimal? Value, decimal KnownValue, bool Complete, int MissingFrom);

public record IngredientAnalysisDto(
    int Position, string Name, Guid? FoodId, string? FoodName, string? Source,
    decimal Quantity, string Unit, string State, string Status,
    decimal? Amount, string? BasisUnit, decimal? Grams, string? ConversionMethod, string? ConversionSource,
    string? Question, string? NutrientStatus, decimal? Calories, IReadOnlyList<string> UnknownNutrients,
    IReadOnlyList<string> Warnings, IReadOnlyList<AllergyMatch> AllergyMatches, bool AllergenInfoMissing);

/// <param name="Completeness">"complete" (every ingredient and core nutrient known), "partial" (some nutrients unknown) or "incomplete" (ingredients unmatched or unmeasured).</param>
public record RecipeAnalysisDto(
    IReadOnlyList<IngredientAnalysisDto> Ingredients,
    decimal Servings, decimal? FinalCookedWeightGrams, decimal? RawWeightGrams, decimal? YieldFactor,
    bool AllIngredientsResolved, string Completeness,
    IReadOnlyList<NutrientValueDto> Total, IReadOnlyList<NutrientValueDto> PerServing, IReadOnlyList<NutrientValueDto>? Per100g,
    IReadOnlyList<string> Warnings, IReadOnlyList<string> Assumptions,
    IReadOnlyList<AllergyMatch> AllergyMatches, int IngredientsWithoutAllergenInfo);

public record RecipeSummaryDto(
    Guid Id, string Name, string? Category, decimal Servings, decimal? CaloriesPerServing, string Completeness,
    int Version, DateTime UpdatedAtUtc, string? ImageUrl, string Source);

public record RecipeDetailDto(
    Guid Id, string Name, string? Description, string? ImageUrl, string? Category, string? PreparationMethod,
    decimal Servings, decimal? FinalCookedWeightGrams, IReadOnlyList<string> DietaryTags, string Source,
    int Version, DateTime CreatedAtUtc, DateTime UpdatedAtUtc,
    IReadOnlyList<RecipeIngredientInput> Ingredients, RecipeAnalysisDto Analysis);

/// <param name="Basis">"servings" or "grams" (cooked weight).</param>
public record RecipePortionDto(string Basis, decimal Amount, int Version, IReadOnlyList<NutrientValueDto> Nutrients);

/// <summary>Give exactly one of Servings (e.g. 1, 2 or 0.5) or CookedGrams.</summary>
public record LogRecipeRequest(string MealType, DateOnly? Date, decimal? Servings = null, decimal? CookedGrams = null);

public record RecipeVersionDto(int Version, DateTime CreatedAtUtc, decimal? CaloriesTotal, bool Complete);

/// <summary>A food or recipe logged recently, for one-tap re-logging.</summary>
public record RecentItemDto(string Kind, Guid? FoodId, Guid? RecipeId, string Name, decimal LastQuantity, string LastUnit,
    decimal? LastServings, DateTime LastLoggedAtUtc, int TimesLogged);
