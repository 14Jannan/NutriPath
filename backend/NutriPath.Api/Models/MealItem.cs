namespace NutriPath.Api.Models;

public enum MealItemKind { Food = 0, Recipe = 1 }

public class MealItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MealId { get; set; }
    public Meal? Meal { get; set; }

    public MealItemKind Kind { get; set; } = MealItemKind.Food;

    // Set for a logged food. Null for a logged recipe, which points at RecipeId instead.
    public Guid? FoodId { get; set; }
    public Food? Food { get; set; }

    // Set for a logged recipe, with the exact recipe version whose nutrition was snapshotted.
    // Editing the recipe later creates a new version and never changes this entry.
    public Guid? RecipeId { get; set; }
    public int? RecipeVersion { get; set; }

    /// <summary>
    /// The amount eaten in <see cref="QuantityUnit"/>: grams for most foods, millilitres for a food
    /// whose nutrients are per volume, cooked grams for a recipe. (The column predates volume support.)
    /// </summary>
    public decimal QuantityGrams { get; set; }
    [System.ComponentModel.DataAnnotations.MaxLength(8)]
    public string QuantityUnit { get; set; } = "g";

    // What the user actually entered before conversion, e.g. 2 tbsp or 1.5 servings.
    public decimal? OriginalQuantity { get; set; }
    [System.ComponentModel.DataAnnotations.MaxLength(20)]
    public string? OriginalUnit { get; set; }
    [System.ComponentModel.DataAnnotations.MaxLength(200)]
    public string? ConversionNote { get; set; }

    // SNAPSHOT — captured at the moment of logging, per our Phase 0
    // design decision. If a food's nutrient values are later corrected
    // by a re-sync (Phase 4), a meal logged last week must NOT silently
    // change its historical numbers. These fields are the actual truth
    // for this specific logged item, forever.
    //
    // Fibre, sugar and sodium hold the KNOWN amount. When the food didn't report a value, the
    // snapshot is 0 and the nutrient is listed in UnknownNutrients, so day totals can say they are
    // incomplete instead of treating unknown as none.
    public decimal CaloriesSnapshot { get; set; }
    public decimal ProteinGramsSnapshot { get; set; }
    public decimal CarbsGramsSnapshot { get; set; }
    public decimal FatGramsSnapshot { get; set; }
    public decimal FiberGramsSnapshot { get; set; }
    public decimal SugarGramsSnapshot { get; set; }
    public decimal SodiumMilligramsSnapshot { get; set; }
    public decimal? SaturatedFatGramsSnapshot { get; set; }
    public decimal? TransFatGramsSnapshot { get; set; }
    public decimal? AddedSugarGramsSnapshot { get; set; }

    /// <summary>Comma-separated nutrient keys whose value was unknown for this item (e.g. "fiber,sodium").</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(300)]
    public string? UnknownNutrients { get; set; }

    // Provenance at logging time: the name and source shown in history even if the food or recipe
    // is later renamed, archived or deleted.
    [System.ComponentModel.DataAnnotations.MaxLength(200)]
    public string? NameSnapshot { get; set; }
    [System.ComponentModel.DataAnnotations.MaxLength(120)]
    public string? SourceSnapshot { get; set; }
    public NutrientDataStatus? NutrientStatusSnapshot { get; set; }

    public DateTime LoggedAtUtc { get; set; } = DateTime.UtcNow;
}
