using System.Linq.Expressions;

namespace NutriPath.Api.Models;

public class Food
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;

    public Guid DataSourceId { get; set; }
    public DataSource? DataSource { get; set; }

    // The ID this food has in the SOURCE system (e.g. USDA's fdcId).
    // Combined with DataSourceId, this is how we detect "have we already
    // imported this exact food before?" on a re-sync, instead of creating
    // duplicates every time.
    public string ExternalId { get; set; } = string.Empty;

    /// <summary>
    /// The reference amount the nutrient values below are for, in <see cref="Basis"/> units: grams
    /// for a mass basis, millilitres for a volume basis (the column name predates volume support).
    /// </summary>
    public decimal ServingSizeGrams { get; set; } = 100m;

    /// <summary>Whether nutrients are per gram or per millilitre. A per-100 mL label is never treated as per 100 g.</summary>
    public MeasurementBasis Basis { get; set; } = MeasurementBasis.Mass;

    // Energy and the three macronutrients are required for any food in the catalogue: a food
    // without them is refused at import rather than guessed.
    public decimal Calories { get; set; }
    public decimal ProteinGrams { get; set; }
    public decimal CarbsGrams { get; set; }
    public decimal FatGrams { get; set; }

    // Null means the source didn't report the value (unknown), which is different from an explicit
    // 0. Totals that include an unknown value are reported as incomplete, never as if it were 0.
    public decimal? FiberGrams { get; set; }
    public decimal? SugarGrams { get; set; }
    public decimal? SodiumMilligrams { get; set; }
    public decimal? SaturatedFatGrams { get; set; }
    public decimal? TransFatGrams { get; set; }
    public decimal? AddedSugarGrams { get; set; }

    /// <summary>
    /// Vitamins and minerals per reference amount, as JSON keyed by <see cref="Services.Nutrition.NutrientCatalog"/>
    /// keys (e.g. {"calcium": 120}). Only reported values are stored; anything absent is unknown.
    /// </summary>
    public string? MicronutrientsJson { get; set; }

    /// <summary>Grams per millilitre, when known from a credible source, for converting volume to mass.</summary>
    public decimal? DensityGramsPerMl { get; set; }
    [System.ComponentModel.DataAnnotations.MaxLength(120)]
    public string? DensitySource { get; set; }

    /// <summary>How trustworthy the nutrient values are. Rows imported before tracking began are <see cref="NutrientDataStatus.Legacy"/>.</summary>
    public NutrientDataStatus NutrientStatus { get; set; } = NutrientDataStatus.Legacy;

    /// <summary>A link to the record at the source (e.g. the Open Food Facts product page), when there is one.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(300)]
    public string? SourceUrl { get; set; }

    /// <summary>When the source last changed this record, if it says.</summary>
    public DateTime? SourceUpdatedAtUtc { get; set; }

    /// <summary>The ingredient list as declared (packaged products), used for allergy matching.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(4000)]
    public string? IngredientsText { get; set; }

    public List<FoodPortion> Portions { get; set; } = new();

    // Comma-separated allergen tags (e.g. "peanuts, milk"). USDA search
    // results don't carry reliable structured allergens, so this is only
    // filled in for manually curated foods; null means "not tagged", not
    // "allergen-free".
    public string? Allergens { get; set; }

    // Set only for foods a user added themselves (e.g. a Sri Lankan dish
    // USDA doesn't have). Those are private: their values aren't verified,
    // so they're never shown to, or suggested for, anyone else.
    // Null means the shared, sourced catalog.
    public Guid? CreatedByUserId { get; set; }

    /// <summary>
    /// The one rule for which foods a user may see, search, log or be
    /// suggested: the shared catalog plus their own additions. Every Foods
    /// query that serves a user goes through this.
    /// </summary>
    // Archived foods disappear from search, logging and AI suggestions. Past meal logs keep
    // their nutrient snapshots, so archiving never changes historical totals.
    public static Expression<Func<Food, bool>> VisibleTo(Guid userId) =>
        f => !f.IsArchived && (f.CreatedByUserId == null || f.CreatedByUserId == userId);

    // Catalogue management (admin portal).
    public bool IsArchived { get; set; }
    // Reviewed by a nutrition reviewer; USDA sync will not overwrite it.
    public bool IsVerified { get; set; }
    [System.ComponentModel.DataAnnotations.MaxLength(60)]
    public string? Category { get; set; }
    [System.ComponentModel.DataAnnotations.MaxLength(200)]
    public string? NameTamil { get; set; }
    [System.ComponentModel.DataAnnotations.MaxLength(200)]
    public string? NameSinhala { get; set; }

    public DateTime ImportedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastUpdatedAtUtc { get; set; } = DateTime.UtcNow;
}