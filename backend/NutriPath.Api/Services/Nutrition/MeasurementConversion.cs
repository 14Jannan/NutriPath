using System.Globalization;
using NutriPath.Api.Models;

namespace NutriPath.Api.Services.Nutrition;

public enum MeasureUnit
{
    Gram, Kilogram, Millilitre, Litre, Teaspoon, Tablespoon, Cup, Piece, Slice, Serving,
}

public enum ConversionMethod
{
    /// <summary>Already in the food's basis unit (g for a per-gram food, mL for a per-mL food).</summary>
    Direct,
    /// <summary>A fixed unit ratio within the same dimension (kg→g, L→mL, tbsp→mL).</summary>
    UnitScale,
    /// <summary>Volume↔mass using the food's documented density.</summary>
    Density,
    /// <summary>A food-specific portion weight (e.g. "1 medium onion = 110 g").</summary>
    Portion,
    /// <summary>The user told us how much it weighed or measured.</summary>
    UserSupplied,
}

/// <summary>
/// The result of converting what the user entered into the amount the food's nutrient values are
/// based on. When the conversion isn't possible without guessing, <see cref="NeedsInput"/> is true
/// and <see cref="Question"/> says what to ask.
/// </summary>
public sealed record ConversionResult(
    bool NeedsInput,
    decimal? Amount,
    string BasisUnit,
    ConversionMethod? Method,
    string? Source,
    string? Question)
{
    public static ConversionResult Ask(string basisUnit, string question) => new(true, null, basisUnit, null, null, question);
}

/// <summary>A measured amount the user supplies when no conversion data exists ("the 2 onions weighed 220 g").</summary>
public sealed record SuppliedMeasure(decimal Quantity, MeasureUnit Unit);

/// <summary>
/// Converts household and metric quantities into a food's measurement basis without assuming
/// 1 mL = 1 g. Volume↔mass needs the food's density or a volume portion; pieces, slices and
/// servings need a food-specific portion weight. Anything else asks the user.
/// </summary>
public static class MeasurementConversion
{
    /// <summary>Metric measuring spoons and cups (Sri Lankan and most non-US recipes): stated, not hidden.</summary>
    public const decimal TeaspoonMl = 5m, TablespoonMl = 15m, CupMl = 250m;
    public const string SpoonCupSource = "Metric measures: 1 tsp = 5 mL, 1 tbsp = 15 mL, 1 cup = 250 mL";

    /// <summary>Largest single quantity accepted, in grams or millilitres after unit scaling.</summary>
    public const decimal MaxAmount = 50_000m;

    private static readonly Dictionary<string, MeasureUnit> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["g"] = MeasureUnit.Gram, ["gram"] = MeasureUnit.Gram, ["grams"] = MeasureUnit.Gram, ["gm"] = MeasureUnit.Gram, ["gms"] = MeasureUnit.Gram, ["gr"] = MeasureUnit.Gram,
        ["kg"] = MeasureUnit.Kilogram, ["kilogram"] = MeasureUnit.Kilogram, ["kilograms"] = MeasureUnit.Kilogram, ["kilo"] = MeasureUnit.Kilogram, ["kilos"] = MeasureUnit.Kilogram,
        ["ml"] = MeasureUnit.Millilitre, ["millilitre"] = MeasureUnit.Millilitre, ["millilitres"] = MeasureUnit.Millilitre, ["milliliter"] = MeasureUnit.Millilitre, ["milliliters"] = MeasureUnit.Millilitre,
        ["l"] = MeasureUnit.Litre, ["litre"] = MeasureUnit.Litre, ["litres"] = MeasureUnit.Litre, ["liter"] = MeasureUnit.Litre, ["liters"] = MeasureUnit.Litre,
        ["tsp"] = MeasureUnit.Teaspoon, ["teaspoon"] = MeasureUnit.Teaspoon, ["teaspoons"] = MeasureUnit.Teaspoon,
        ["tbsp"] = MeasureUnit.Tablespoon, ["tablespoon"] = MeasureUnit.Tablespoon, ["tablespoons"] = MeasureUnit.Tablespoon, ["tbs"] = MeasureUnit.Tablespoon,
        ["cup"] = MeasureUnit.Cup, ["cups"] = MeasureUnit.Cup,
        ["piece"] = MeasureUnit.Piece, ["pieces"] = MeasureUnit.Piece, ["pc"] = MeasureUnit.Piece, ["pcs"] = MeasureUnit.Piece, ["nos"] = MeasureUnit.Piece, ["whole"] = MeasureUnit.Piece, ["item"] = MeasureUnit.Piece, ["items"] = MeasureUnit.Piece,
        ["slice"] = MeasureUnit.Slice, ["slices"] = MeasureUnit.Slice,
        ["serving"] = MeasureUnit.Serving, ["servings"] = MeasureUnit.Serving, ["portion"] = MeasureUnit.Serving, ["portions"] = MeasureUnit.Serving,
    };

    public static bool TryParseUnit(string? text, out MeasureUnit unit)
    {
        unit = default;
        return text is not null && Aliases.TryGetValue(text.Trim().TrimEnd('.'), out unit);
    }

    /// <summary>The canonical short code used in APIs and stored records.</summary>
    public static string Code(MeasureUnit unit) => unit switch
    {
        MeasureUnit.Gram => "g", MeasureUnit.Kilogram => "kg", MeasureUnit.Millilitre => "ml", MeasureUnit.Litre => "l",
        MeasureUnit.Teaspoon => "tsp", MeasureUnit.Tablespoon => "tbsp", MeasureUnit.Cup => "cup",
        MeasureUnit.Piece => "piece", MeasureUnit.Slice => "slice", MeasureUnit.Serving => "serving",
        _ => throw new ArgumentOutOfRangeException(nameof(unit)),
    };

    public static bool IsMass(MeasureUnit u) => u is MeasureUnit.Gram or MeasureUnit.Kilogram;
    public static bool IsVolume(MeasureUnit u) => u is MeasureUnit.Millilitre or MeasureUnit.Litre or MeasureUnit.Teaspoon or MeasureUnit.Tablespoon or MeasureUnit.Cup;
    public static bool IsCount(MeasureUnit u) => u is MeasureUnit.Piece or MeasureUnit.Slice or MeasureUnit.Serving;

    public static string BasisUnit(MeasurementBasis basis) => basis == MeasurementBasis.Volume ? "ml" : "g";

    /// <summary>Grams for a mass unit, millilitres for a volume unit.</summary>
    public static decimal ToBaseAmount(decimal quantity, MeasureUnit unit) => unit switch
    {
        MeasureUnit.Gram or MeasureUnit.Millilitre => quantity,
        MeasureUnit.Kilogram or MeasureUnit.Litre => quantity * 1000m,
        MeasureUnit.Teaspoon => quantity * TeaspoonMl,
        MeasureUnit.Tablespoon => quantity * TablespoonMl,
        MeasureUnit.Cup => quantity * CupMl,
        _ => throw new ArgumentOutOfRangeException(nameof(unit), "Count units have no fixed size."),
    };

    /// <summary>Checks a user-entered quantity: positive, finite and not absurdly large.</summary>
    public static string? ValidateQuantity(decimal quantity, MeasureUnit unit)
    {
        if (quantity <= 0) return "Quantity must be greater than zero.";
        if (IsCount(unit) && quantity > 1000) return "That's more pieces than a single entry can hold.";
        if (!IsCount(unit) && ToBaseAmount(quantity, unit) > MaxAmount) return "That quantity is too large for one entry (max 50 kg or 50 L).";
        return null;
    }

    /// <param name="food">The food whose nutrient basis and density apply.</param>
    /// <param name="portions">Portions visible to this user for the food (shared and their own).</param>
    /// <param name="supplied">What the user said the amount weighed or measured, when asked.</param>
    public static ConversionResult Convert(decimal quantity, MeasureUnit unit, Food food,
        IReadOnlyCollection<FoodPortion> portions, SuppliedMeasure? supplied = null)
    {
        var basisUnit = BasisUnit(food.Basis);
        if (ValidateQuantity(quantity, unit) is { } invalid)
            throw new ArgumentException(invalid);

        if (supplied is not null)
        {
            if (ValidateQuantity(supplied.Quantity, supplied.Unit) is { } bad) throw new ArgumentException(bad);
            if (IsCount(supplied.Unit)) throw new ArgumentException("Give the measured amount in grams or millilitres.");
            var measured = Convert(supplied.Quantity, supplied.Unit, food, portions);
            return measured.NeedsInput
                ? measured
                : measured with { Method = ConversionMethod.UserSupplied, Source = Join("Measured by you", measured.Source) };
        }

        if (IsCount(unit))
        {
            var portion = FindPortion(portions, unit);
            if (portion is null)
                return ConversionResult.Ask(basisUnit,
                    $"How much does {Describe(quantity, unit)} of {food.Name} weigh? Enter grams{(food.Basis == MeasurementBasis.Volume ? " or millilitres" : "")}.");
            return new(false, quantity * portion.Amount, basisUnit, ConversionMethod.Portion,
                $"{portion.Label} = {Format(portion.Amount)} {basisUnit} ({portion.Source})", null);
        }

        var baseAmount = ToBaseAmount(quantity, unit);
        var scaleSource = unit is MeasureUnit.Teaspoon or MeasureUnit.Tablespoon or MeasureUnit.Cup ? SpoonCupSource : null;
        var sameDimension = food.Basis == MeasurementBasis.Mass ? IsMass(unit) : IsVolume(unit);
        if (sameDimension)
            return new(false, baseAmount, basisUnit,
                unit is MeasureUnit.Gram or MeasureUnit.Millilitre ? ConversionMethod.Direct : ConversionMethod.UnitScale, scaleSource, null);

        // Volume entered for a per-gram food, or mass entered for a per-mL food.
        // A volume portion for exactly this household unit (e.g. USDA "1 tbsp = 13.6 g") beats a density.
        if (IsVolume(unit) && FindPortion(portions, unit) is { } volumePortion)
            return new(false, quantity * volumePortion.Amount, basisUnit, ConversionMethod.Portion,
                $"{volumePortion.Label} = {Format(volumePortion.Amount)} {basisUnit} ({volumePortion.Source})", null);

        if (food.DensityGramsPerMl is { } density && density > 0)
        {
            var amount = food.Basis == MeasurementBasis.Mass ? baseAmount * density : baseAmount / density;
            return new(false, amount, basisUnit, ConversionMethod.Density,
                Join($"Density {Format(density)} g/mL ({food.DensitySource ?? "food record"})", scaleSource), null);
        }

        return food.Basis == MeasurementBasis.Mass
            ? ConversionResult.Ask(basisUnit,
                $"{food.Name}'s nutrition is per gram, and there's no verified density to convert {Describe(quantity, unit)}. How many grams was it?")
            : ConversionResult.Ask(basisUnit,
                $"{food.Name}'s nutrition is per millilitre, and there's no verified density to convert {Describe(quantity, unit)}. How many millilitres was it?");
    }

    private static FoodPortion? FindPortion(IReadOnlyCollection<FoodPortion> portions, MeasureUnit unit)
    {
        var code = Code(unit);
        // A user's own portion (they weighed it) wins over a shared reference portion.
        return portions.Where(p => p.Amount > 0 && string.Equals(p.Unit, code, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.CreatedByUserId is null ? 1 : 0).ThenByDescending(p => p.CreatedAtUtc).FirstOrDefault();
    }

    private static string Describe(decimal quantity, MeasureUnit unit)
    {
        var code = Code(unit);
        var plural = quantity == 1 || unit is MeasureUnit.Gram or MeasureUnit.Kilogram or MeasureUnit.Millilitre
            or MeasureUnit.Litre or MeasureUnit.Teaspoon or MeasureUnit.Tablespoon ? code : code + "s";
        return $"{Format(quantity)} {plural}";
    }

    public static string Format(decimal value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Join(string a, string? b) => b is null ? a : $"{a}; {b}";
}
