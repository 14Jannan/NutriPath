namespace NutriPath.Api.DTOs;

/// <param name="QuantityGrams">
/// The amount in the food's basis unit (grams, or millilitres for a per-mL food). Used when
/// <paramref name="Unit"/> is not given, which is how existing clients log.
/// </param>
/// <param name="Quantity">The amount as the user entered it, in <paramref name="Unit"/> (e.g. 2 tbsp).</param>
/// <param name="Unit">g, kg, ml, l, tsp, tbsp, cup, piece, slice or serving.</param>
/// <param name="MeasuredQuantity">When asked, what the amount actually weighed or measured.</param>
/// <param name="MeasuredUnit">g, kg, ml or l for <paramref name="MeasuredQuantity"/>.</param>
public record LogMealItemRequest(Guid FoodId, decimal QuantityGrams, string MealType, DateOnly? Date,
    decimal? Quantity = null, string? Unit = null, decimal? MeasuredQuantity = null, string? MeasuredUnit = null);

public record MealItemResponse(
    Guid Id, string FoodName, decimal QuantityGrams,
    decimal Calories, decimal ProteinGrams, decimal CarbsGrams,
    decimal FatGrams, decimal FiberGrams, decimal SugarGrams, decimal SodiumMilligrams,
    // "g" or "ml" (QuantityGrams is in this unit).
    string QuantityUnit = "g",
    // Nutrients whose value was unknown for this item; the figures above exclude them.
    IReadOnlyList<string>? UnknownNutrients = null,
    string Kind = "Food",
    string? Source = null,
    string? NutrientStatus = null,
    decimal? OriginalQuantity = null,
    string? OriginalUnit = null,
    Guid? RecipeId = null,
    int? RecipeVersion = null,
    string? ConversionNote = null);

public record MealGroupResponse(string MealType, List<MealItemResponse> Items, decimal TotalCalories);

/// <param name="IncompleteNutrients">
/// Nutrients that at least one logged item didn't report, so the day's figure for them is a known
/// minimum rather than a complete total.
/// </param>
public record DailyMealsResponse(
    DateOnly Date,
    List<MealGroupResponse> Meals,
    decimal TotalCalories, decimal TotalProteinGrams, decimal TotalCarbsGrams,
    decimal TotalFatGrams, decimal TotalFiberGrams,
    IReadOnlyList<string>? IncompleteNutrients = null,
    decimal TotalSugarGrams = 0,
    decimal TotalSodiumMilligrams = 0);
