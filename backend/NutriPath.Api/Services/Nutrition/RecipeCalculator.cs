using System.Text.RegularExpressions;
using NutriPath.Api.Models;

namespace NutriPath.Api.Services.Nutrition;

public enum IngredientStatus
{
    /// <summary>Matched to a food and converted: its nutrients count.</summary>
    Calculated,
    /// <summary>Matched, but the amount can't be converted without the user's measurement.</summary>
    NeedsMeasurement,
    /// <summary>Not yet matched to a food in the catalogue.</summary>
    Unmatched,
}

/// <param name="Food">The confirmed food, or null while unmatched.</param>
/// <param name="Portions">Portions of that food this user may use.</param>
/// <param name="Measured">What the user said the amount weighed or measured, if asked.</param>
public sealed record IngredientLine(
    int Position, string Name, decimal Quantity, MeasureUnit Unit, IngredientState State,
    Food? Food, IReadOnlyCollection<FoodPortion> Portions, SuppliedMeasure? Measured = null, string? SourceName = null);

public sealed record IngredientResult(
    int Position, string Name, Guid? FoodId, string? FoodName, string? SourceName,
    decimal Quantity, string Unit, IngredientState State, IngredientStatus Status,
    decimal? Amount, string? BasisUnit, decimal? Grams, ConversionMethod? Method, string? ConversionSource,
    string? Question, NutrientAmounts Nutrients, NutrientDataStatus? NutrientStatus, IReadOnlyList<string> Warnings);

/// <summary>
/// The deterministic result of a recipe calculation. All values are unrounded; presentation
/// rounding happens in the API layer.
/// </summary>
public sealed record RecipeCalculation(
    IReadOnlyList<IngredientResult> Ingredients,
    IReadOnlyDictionary<string, NutrientTotal> Totals,
    decimal Servings,
    decimal? FinalCookedWeightGrams,
    decimal? RawWeightGrams,
    bool RawWeightComplete,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Assumptions)
{
    /// <summary>Every ingredient is matched and converted (individual nutrients may still be unknown).</summary>
    public bool AllIngredientsResolved => Ingredients.All(i => i.Status == IngredientStatus.Calculated);

    /// <summary>Cooked weight ÷ raw weight, when both are known. Informational only.</summary>
    public decimal? YieldFactor => RawWeightComplete && RawWeightGrams > 0 && FinalCookedWeightGrams > 0
        ? FinalCookedWeightGrams / RawWeightGrams : null;

    /// <summary>Total ÷ number of servings.</summary>
    public IReadOnlyDictionary<string, NutrientTotal> PerServing => NutrientMath.Scale(Totals, 1m / Servings);

    /// <summary>Total × 100 ÷ final cooked weight; null when the cooked weight wasn't given.</summary>
    public IReadOnlyDictionary<string, NutrientTotal>? Per100Grams =>
        FinalCookedWeightGrams is > 0 and var cooked ? NutrientMath.Scale(Totals, 100m / cooked) : null;

    /// <summary>Total × eaten cooked grams ÷ final cooked weight.</summary>
    public IReadOnlyDictionary<string, NutrientTotal> ForCookedGrams(decimal grams)
    {
        if (FinalCookedWeightGrams is not > 0)
            throw new InvalidOperationException("Weigh the finished dish and add its cooked weight to log by weight.");
        if (grams <= 0) throw new ArgumentException("The amount eaten must be greater than zero.");
        if (grams > FinalCookedWeightGrams * 1.0001m)
            throw new ArgumentException("That's more than the whole recipe weighs.");
        return NutrientMath.Scale(Totals, grams / FinalCookedWeightGrams.Value);
    }

    /// <summary>Total × servings eaten ÷ servings in the recipe (0.5 for half a serving).</summary>
    public IReadOnlyDictionary<string, NutrientTotal> ForServings(decimal servings)
    {
        if (servings <= 0) throw new ArgumentException("Servings eaten must be greater than zero.");
        if (servings > Servings * 1.0001m) throw new ArgumentException("That's more servings than the recipe makes.");
        return NutrientMath.Scale(Totals, servings / Servings);
    }
}

/// <summary>
/// Calculates recipe nutrition from ingredients. The LLM never does this arithmetic: it only
/// explains numbers produced here.
/// <list type="bullet">
/// <item>Ingredient nutrient = reference value × ingredient amount ÷ reference amount (in the food's basis unit).</item>
/// <item>Recipe total = sum of ingredient nutrients; a nutrient any ingredient lacks is incomplete, never zero.</item>
/// <item>Per serving = total ÷ servings; per 100 g = total × 100 ÷ final cooked weight.</item>
/// </list>
/// Cooking changes weight (water loss or gain), which the final cooked weight accounts for. No
/// nutrient-retention or oil-absorption factors are applied: NutriPath has no credible
/// per-dish data for them, so totals assume every ingredient's nutrients end up in the dish.
/// </summary>
public static class RecipeCalculator
{
    public const int MaxIngredients = 60;
    public const decimal MaxServings = 100;

    public const string NoRetentionAssumption =
        "Nutrients of every ingredient are assumed to end up in the dish. No cooking losses, retention factors or oil absorption are applied.";
    public const string CookedWeightAssumption =
        "Per-100 g and by-weight values use the final cooked weight you entered.";

    private static readonly Regex CookedWords = new(@"\b(cooked|boiled|fried|roasted|baked|steamed|grilled|stewed|curried)\b", RegexOptions.IgnoreCase);
    private static readonly Regex RawWords = new(@"\b(raw|uncooked|dry|dried)\b", RegexOptions.IgnoreCase);

    public static string? ValidateHeader(decimal servings, decimal? finalCookedWeightGrams, int ingredientCount)
    {
        if (servings <= 0) return "Servings must be greater than zero.";
        if (servings > MaxServings) return $"A recipe can make at most {MaxServings} servings.";
        if (finalCookedWeightGrams is { } cooked && cooked <= 0) return "Final cooked weight must be greater than zero (leave it empty if you didn't weigh it).";
        if (finalCookedWeightGrams > MeasurementConversion.MaxAmount) return "Final cooked weight is too large (max 50 kg).";
        if (ingredientCount == 0) return "Add at least one ingredient.";
        if (ingredientCount > MaxIngredients) return $"A recipe can have at most {MaxIngredients} ingredients.";
        return null;
    }

    public static RecipeCalculation Calculate(decimal servings, decimal? finalCookedWeightGrams, IReadOnlyList<IngredientLine> lines)
    {
        if (ValidateHeader(servings, finalCookedWeightGrams, lines.Count) is { } problem)
            throw new ArgumentException(problem);

        var results = lines.OrderBy(l => l.Position).Select(Calculate).ToList();
        var totals = NutrientMath.Sum(results.Select(r => r.Nutrients).ToList());

        var rawComplete = results.All(r => r.Grams is not null);
        var raw = results.Sum(r => r.Grams ?? 0);
        var warnings = new List<string>();
        var assumptions = new List<string> { NoRetentionAssumption };
        if (finalCookedWeightGrams is not null) assumptions.Add(CookedWeightAssumption);
        else warnings.Add("Add the final cooked weight to see values per 100 g and to log by weight.");

        if (rawComplete && finalCookedWeightGrams is { } cooked && raw > 0)
        {
            var yield = cooked / raw;
            if (yield > 2.5m)
                warnings.Add("The cooked weight is much more than the ingredients weigh. Check it, or add water or stock as an ingredient.");
            else if (yield < 0.2m)
                warnings.Add("The cooked weight is much less than the ingredients weigh. Check that it's the weight of the finished dish.");
        }
        var unresolved = results.Count(r => r.Status != IngredientStatus.Calculated);
        if (unresolved > 0)
            warnings.Add($"{unresolved} ingredient{(unresolved == 1 ? " needs" : "s need")} a food match or a measurement before the totals are complete.");

        return new RecipeCalculation(results, totals, servings, finalCookedWeightGrams, rawComplete ? raw : null, rawComplete, warnings, assumptions);
    }

    private static IngredientResult Calculate(IngredientLine line)
    {
        var unit = MeasurementConversion.Code(line.Unit);
        var unknown = new NutrientAmounts([]);
        var warnings = new List<string>();
        if (MeasurementConversion.ValidateQuantity(line.Quantity, line.Unit) is { } bad)
            throw new ArgumentException($"{line.Name}: {bad}");

        if (line.Food is not { } food)
            return new IngredientResult(line.Position, line.Name, null, null, null, line.Quantity, unit, line.State,
                IngredientStatus.Unmatched, null, null, null, null, null,
                $"Which food in the catalogue is \"{line.Name}\"?", unknown, null, warnings);

        if (food.ServingSizeGrams <= 0) throw new ArgumentException($"{food.Name} has no valid reference amount.");

        var conversion = MeasurementConversion.Convert(line.Quantity, line.Unit, food, line.Portions, line.Measured);
        var basisUnit = MeasurementConversion.BasisUnit(food.Basis);
        if (conversion.NeedsInput)
            return new IngredientResult(line.Position, line.Name, food.Id, food.Name, line.SourceName, line.Quantity, unit, line.State,
                IngredientStatus.NeedsMeasurement, null, basisUnit, null, null, null, conversion.Question, unknown, food.NutrientStatus, warnings);

        var amount = conversion.Amount!.Value;
        // Ingredient nutrient = reference value × amount ÷ reference amount.
        var nutrients = NutrientAmounts.FromFood(food).Scale(amount / food.ServingSizeGrams);
        decimal? grams = food.Basis == MeasurementBasis.Mass ? amount
            : food.DensityGramsPerMl is > 0 ? amount * food.DensityGramsPerMl : null;

        // A food recorded raw used as a cooked weight (or the reverse) gives very different numbers.
        if (line.State == IngredientState.Cooked && RawWords.IsMatch(food.Name))
            warnings.Add($"You weighed {line.Name} cooked, but \"{food.Name}\" is a raw food. Choose a cooked match or enter the raw weight.");
        if (line.State == IngredientState.Raw && CookedWords.IsMatch(food.Name))
            warnings.Add($"You weighed {line.Name} raw, but \"{food.Name}\" is a cooked food. Choose a raw match or enter the cooked weight.");
        if (food.NutrientStatus == NutrientDataStatus.Legacy)
            warnings.Add($"\"{food.Name}\" was imported before missing values were tracked; a 0 may mean not reported.");

        return new IngredientResult(line.Position, line.Name, food.Id, food.Name, line.SourceName, line.Quantity, unit, line.State,
            IngredientStatus.Calculated, amount, basisUnit, grams, conversion.Method, conversion.Source, null, nutrients,
            food.NutrientStatus, warnings);
    }
}
