namespace NutriPath.Api.Services;

/// <param name="IncompleteNutrients">
/// Nutrient keys that some logged item didn't report: those totals are known minimums, not complete.
/// </param>
public record DailyTotals(
    decimal Calories, decimal Protein, decimal Carbs, decimal Fat, decimal Fiber, decimal Sugar, decimal Sodium,
    IReadOnlyList<string>? IncompleteNutrients = null);

public interface INutritionCalculationService
{
    Task<DailyTotals> GetDailyTotalsAsync(Guid userId, DateOnly date);
}
