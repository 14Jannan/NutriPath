using System.ComponentModel.DataAnnotations;

namespace NutriPath.Api.Models;

public enum IngredientState { Unknown = 0, Raw = 1, Cooked = 2 }

/// <summary>
/// A user's own recipe. Its nutrition is always calculated by the backend from its ingredients;
/// nobody types the final calories. Private to its owner.
/// </summary>
public class Recipe
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OwnerUserId { get; set; }

    [MaxLength(120)] public string Name { get; set; } = string.Empty;
    [MaxLength(1000)] public string? Description { get; set; }
    [MaxLength(500)] public string? ImageUrl { get; set; }
    [MaxLength(60)] public string? Category { get; set; }
    [MaxLength(4000)] public string? PreparationMethod { get; set; }

    /// <summary>How many servings the whole recipe makes.</summary>
    public decimal Servings { get; set; } = 1;
    /// <summary>The weighed weight of the finished dish. Needed for per-100 g values and logging by weight.</summary>
    public decimal? FinalCookedWeightGrams { get; set; }

    public List<string> DietaryTags { get; set; } = new();

    /// <summary>"manual" or "ai-assisted" (ingredients extracted by AI, then confirmed by the user).</summary>
    [MaxLength(20)] public string Source { get; set; } = "manual";

    /// <summary>Bumped on every save; a concurrency token, so two edits can't silently overwrite each other.</summary>
    public int Version { get; set; } = 1;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Deleted recipes are hidden but kept, so meals that logged them still point somewhere.</summary>
    public DateTime? DeletedAtUtc { get; set; }

    // Cached from the latest calculation, for recipe lists (the version snapshot is the record).
    public decimal? CachedCaloriesPerServing { get; set; }
    /// <summary>complete, partial or incomplete.</summary>
    [MaxLength(12)] public string CachedCompleteness { get; set; } = "incomplete";

    public List<RecipeIngredient> Ingredients { get; set; } = new();
}

public class RecipeIngredient
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RecipeId { get; set; }
    public int Position { get; set; }

    /// <summary>The catalogue food the user confirmed for this ingredient. Null while unmatched.</summary>
    public Guid? FoodId { get; set; }
    public Food? Food { get; set; }

    /// <summary>What the user called it ("2 big onions" → "onion").</summary>
    [MaxLength(120)] public string Name { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    [MaxLength(20)] public string Unit { get; set; } = "g";
    public IngredientState State { get; set; }

    /// <summary>What the user said it weighed or measured, when the unit couldn't be converted otherwise.</summary>
    public decimal? MeasuredQuantity { get; set; }
    [MaxLength(8)] public string? MeasuredUnit { get; set; }

    // The conversion used at the last save (for display and audit; recalculated on every save).
    public decimal? NormalizedAmount { get; set; }
    [MaxLength(4)] public string? NormalizedUnit { get; set; }
    [MaxLength(20)] public string? ConversionMethod { get; set; }
    [MaxLength(300)] public string? ConversionSource { get; set; }

    [MaxLength(200)] public string? Note { get; set; }
}

/// <summary>
/// An immutable copy of a recipe as saved, with its calculated nutrition. Meals log a version, so
/// editing the recipe never changes what was recorded.
/// </summary>
public class RecipeVersion
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RecipeId { get; set; }
    public int Version { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    /// <summary>The recipe, its ingredients, conversions and calculated totals as JSON.</summary>
    public string SnapshotJson { get; set; } = "{}";
}
