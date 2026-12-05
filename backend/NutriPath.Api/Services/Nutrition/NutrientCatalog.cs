using System.Text.Json;
using NutriPath.Api.Models;

namespace NutriPath.Api.Services.Nutrition;

/// <param name="Key">Stable camelCase key used in APIs, JSON columns and AI context.</param>
/// <param name="Unit">kcal, g, mg or µg.</param>
/// <param name="Core">Core nutrients are always reported (known or unknown) for every food.</param>
public sealed record NutrientDefinition(string Key, string Label, string Unit, bool Core);

/// <summary>The nutrients NutriPath tracks, with their units. One list for every calculation.</summary>
public static class NutrientCatalog
{
    public const string Calories = "calories";
    public const string Protein = "protein";
    public const string Carbs = "carbs";
    public const string Fat = "fat";
    public const string SaturatedFat = "saturatedFat";
    public const string TransFat = "transFat";
    public const string Fiber = "fiber";
    public const string Sugar = "sugar";
    public const string AddedSugar = "addedSugar";
    public const string Sodium = "sodium";

    public static readonly IReadOnlyList<NutrientDefinition> All =
    [
        new(Calories, "Energy", "kcal", true),
        new(Protein, "Protein", "g", true),
        new(Carbs, "Carbohydrate", "g", true),
        new(Fat, "Fat", "g", true),
        new(SaturatedFat, "Saturated fat", "g", true),
        new(TransFat, "Trans fat", "g", true),
        new(Fiber, "Fibre", "g", true),
        new(Sugar, "Total sugars", "g", true),
        new(AddedSugar, "Added sugars", "g", true),
        new(Sodium, "Sodium", "mg", true),
        new("vitaminA", "Vitamin A", "µg", false),
        new("thiamin", "Thiamin (B1)", "mg", false),
        new("riboflavin", "Riboflavin (B2)", "mg", false),
        new("vitaminB6", "Vitamin B6", "mg", false),
        new("folate", "Folate", "µg", false),
        new("vitaminB12", "Vitamin B12", "µg", false),
        new("vitaminC", "Vitamin C", "mg", false),
        new("vitaminD", "Vitamin D", "µg", false),
        new("vitaminE", "Vitamin E", "mg", false),
        new("vitaminK", "Vitamin K", "µg", false),
        new("calcium", "Calcium", "mg", false),
        new("iron", "Iron", "mg", false),
        new("magnesium", "Magnesium", "mg", false),
        new("potassium", "Potassium", "mg", false),
        new("phosphorus", "Phosphorus", "mg", false),
        new("zinc", "Zinc", "mg", false),
        new("iodine", "Iodine", "µg", false),
    ];

    private static readonly Dictionary<string, NutrientDefinition> ByKey = All.ToDictionary(n => n.Key, StringComparer.Ordinal);

    public static IEnumerable<NutrientDefinition> Core => All.Where(n => n.Core);
    public static bool IsKnownKey(string key) => ByKey.ContainsKey(key);
    public static NutrientDefinition? Find(string key) => ByKey.GetValueOrDefault(key);

    /// <summary>Grams per one of the nutrient's units, for converting sources that report everything in grams (Open Food Facts).</summary>
    public static decimal GramsPerUnit(string unit) => unit switch
    {
        "g" => 1m,
        "mg" => 0.001m,
        "µg" => 0.000001m,
        _ => throw new ArgumentOutOfRangeException(nameof(unit)),
    };

    public static IReadOnlyDictionary<string, decimal> ReadMicronutrients(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, decimal>();
        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, decimal>>(json) ?? [];
            return values.Where(kv => ByKey.TryGetValue(kv.Key, out var d) && !d.Core && kv.Value >= 0)
                .ToDictionary(kv => kv.Key, kv => kv.Value);
        }
        catch (JsonException)
        {
            return new Dictionary<string, decimal>();
        }
    }

    public static string? WriteMicronutrients(IReadOnlyDictionary<string, decimal>? values)
    {
        if (values is null) return null;
        var clean = values.Where(kv => ByKey.TryGetValue(kv.Key, out var d) && !d.Core && kv.Value >= 0)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        return clean.Count == 0 ? null : JsonSerializer.Serialize(clean);
    }
}

/// <summary>
/// Nutrient amounts where null means unknown. Immutable; arithmetic keeps unknowns unknown and
/// never rounds (rounding happens only when values are presented).
/// </summary>
public sealed class NutrientAmounts
{
    private readonly Dictionary<string, decimal?> _values;

    public NutrientAmounts(IEnumerable<KeyValuePair<string, decimal?>> values)
    {
        _values = new Dictionary<string, decimal?>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            if (!NutrientCatalog.IsKnownKey(key)) continue;
            if (value is < 0) throw new ArgumentOutOfRangeException(key, "Nutrient amounts can't be negative.");
            _values[key] = value;
        }
        // Core nutrients are always present, as unknown when not given.
        foreach (var core in NutrientCatalog.Core)
            _values.TryAdd(core.Key, null);
    }

    /// <summary>The value, or null when unknown. Untracked micronutrients are also null (unknown).</summary>
    public decimal? this[string key] => _values.GetValueOrDefault(key);

    /// <summary>Every nutrient this set reports on, known or unknown.</summary>
    public IEnumerable<string> Keys => _values.Keys;

    public IEnumerable<string> UnknownCoreKeys => NutrientCatalog.Core.Select(c => c.Key).Where(k => _values[k] is null);

    public NutrientAmounts Scale(decimal factor)
    {
        if (factor < 0) throw new ArgumentOutOfRangeException(nameof(factor));
        return new NutrientAmounts(_values.Select(kv => KeyValuePair.Create(kv.Key, kv.Value * factor)));
    }

    public IReadOnlyDictionary<string, decimal?> ToDictionary() => _values;

    /// <summary>The food's values per its reference amount (<see cref="Food.ServingSizeGrams"/> in its basis unit).</summary>
    public static NutrientAmounts FromFood(Food food)
    {
        var values = new Dictionary<string, decimal?>
        {
            [NutrientCatalog.Calories] = food.Calories,
            [NutrientCatalog.Protein] = food.ProteinGrams,
            [NutrientCatalog.Carbs] = food.CarbsGrams,
            [NutrientCatalog.Fat] = food.FatGrams,
            [NutrientCatalog.SaturatedFat] = food.SaturatedFatGrams,
            [NutrientCatalog.TransFat] = food.TransFatGrams,
            [NutrientCatalog.Fiber] = food.FiberGrams,
            [NutrientCatalog.Sugar] = food.SugarGrams,
            [NutrientCatalog.AddedSugar] = food.AddedSugarGrams,
            [NutrientCatalog.Sodium] = food.SodiumMilligrams,
        };
        foreach (var (key, value) in NutrientCatalog.ReadMicronutrients(food.MicronutrientsJson))
            values[key] = value;
        return new NutrientAmounts(values);
    }
}

/// <param name="KnownAmount">Sum of the parts whose value is known (a lower bound when incomplete).</param>
/// <param name="KnownParts">How many parts reported this nutrient.</param>
/// <param name="UnknownParts">How many parts didn't, so the total isn't complete.</param>
public sealed record NutrientTotal(string Key, decimal KnownAmount, int KnownParts, int UnknownParts)
{
    public bool IsComplete => UnknownParts == 0;
    /// <summary>The total when every part is known; otherwise null (unknown), never a silent partial sum.</summary>
    public decimal? Amount => IsComplete ? KnownAmount : null;

    public NutrientTotal Scale(decimal factor) => this with { KnownAmount = KnownAmount * factor };
}

public static class NutrientMath
{
    /// <summary>
    /// Adds parts nutrient by nutrient. A nutrient is complete only if every part reports it; a part
    /// that doesn't track a micronutrient at all counts as unknown for it.
    /// </summary>
    public static IReadOnlyDictionary<string, NutrientTotal> Sum(IReadOnlyCollection<NutrientAmounts> parts)
    {
        var keys = NutrientCatalog.Core.Select(c => c.Key)
            .Concat(parts.SelectMany(p => p.Keys)).Distinct(StringComparer.Ordinal);
        var totals = new Dictionary<string, NutrientTotal>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            decimal known = 0;
            int knownParts = 0, unknownParts = 0;
            foreach (var part in parts)
            {
                if (part[key] is { } value) { known += value; knownParts++; }
                else unknownParts++;
            }
            totals[key] = new NutrientTotal(key, known, knownParts, unknownParts);
        }
        return totals;
    }

    public static IReadOnlyDictionary<string, NutrientTotal> Scale(IReadOnlyDictionary<string, NutrientTotal> totals, decimal factor) =>
        totals.ToDictionary(kv => kv.Key, kv => kv.Value.Scale(factor), StringComparer.Ordinal);

    /// <summary>Presentation rounding: kcal and mg to whole numbers below 10 kept at 1 dp; grams to 1 dp; µg to 1 dp.</summary>
    public static decimal Present(decimal value, string key) =>
        NutrientCatalog.Find(key)?.Unit switch
        {
            "kcal" => Math.Round(value, value < 10 ? 1 : 0, MidpointRounding.AwayFromZero),
            "mg" => Math.Round(value, value < 10 ? 2 : 0, MidpointRounding.AwayFromZero),
            _ => Math.Round(value, value < 1 ? 2 : 1, MidpointRounding.AwayFromZero),
        };
}
