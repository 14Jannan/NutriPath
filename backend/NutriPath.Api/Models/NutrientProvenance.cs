namespace NutriPath.Api.Models;

/// <summary>
/// How much a food's nutrient values can be trusted. Stored per food, and copied into every meal
/// snapshot and recipe ingredient so history keeps the provenance it was logged with.
/// </summary>
public enum NutrientDataStatus
{
    /// <summary>
    /// Imported before provenance was tracked. A stored 0 may mean "none" or "not reported", so the
    /// value is shown with a caution. Existing rows are never rewritten to null automatically.
    /// </summary>
    Legacy = 0,
    /// <summary>Copied from a named external source (USDA, Open Food Facts, a food composition table).</summary>
    SourceReported = 1,
    /// <summary>Entered by a user from a label or recipe; private to them and not independently checked.</summary>
    UserEntered = 2,
    /// <summary>Derived by a stated calculation (e.g. sodium from salt, a recipe from its ingredients).</summary>
    Estimated = 3,
    /// <summary>Checked by a nutrition reviewer in the admin portal.</summary>
    Verified = 4,
}

/// <summary>What the reference amount of a food's nutrient values is measured in.</summary>
public enum MeasurementBasis
{
    /// <summary>Nutrients per <see cref="Food.ServingSizeGrams"/> grams (usually 100 g).</summary>
    Mass = 0,
    /// <summary>Nutrients per <see cref="Food.ServingSizeGrams"/> millilitres (e.g. per 100 mL on a drink label).</summary>
    Volume = 1,
}

/// <summary>
/// A food-specific portion with a known amount, such as "1 medium onion = 110 g" or a product's
/// declared serving. This is what makes "2 pieces" or "1 cup" convertible without guessing.
/// </summary>
public class FoodPortion
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid FoodId { get; set; }

    /// <summary>The unit this portion answers: piece, slice, serving, cup, tbsp or tsp.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(20)]
    public string Unit { get; set; } = string.Empty;

    /// <summary>Human description, e.g. "1 medium onion" or "1 bottle (330 mL)".</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(120)]
    public string Label { get; set; } = string.Empty;

    /// <summary>How much one portion is, in the food's measurement basis (grams or millilitres).</summary>
    public decimal Amount { get; set; }

    /// <summary>Where the portion weight came from (e.g. "USDA portion data", "Product label", "Weighed by you").</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(120)]
    public string Source { get; set; } = string.Empty;

    /// <summary>Set for a portion a user supplied; such portions are private to them.</summary>
    public Guid? CreatedByUserId { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
