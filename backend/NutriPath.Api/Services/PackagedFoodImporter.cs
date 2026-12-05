using System.Globalization;
using Microsoft.EntityFrameworkCore;
using NutriPath.Api.Data;
using NutriPath.Api.DTOs;
using NutriPath.Api.Models;
using NutriPath.Api.Services.Nutrition;

namespace NutriPath.Api.Services;

/// <summary>A scanned product turned into a loggable food, plus what it means for this user's allergies.</summary>
/// <param name="MeasurementBasis">Human description of the source basis (kept for existing clients).</param>
/// <param name="Basis">"g" when nutrients are per 100 g, "ml" when per 100 mL.</param>
/// <param name="BasisConfirmed">
/// False when the source didn't say whether the product is measured by weight or volume, so the
/// app asks the user to check the label before relying on it.
/// </param>
/// <param name="MissingNutrients">Nutrients the source doesn't report: unknown, not zero.</param>
/// <param name="DerivedValues">Values calculated from other reported values, with the formula.</param>
/// <param name="Serving">The product's declared serving, when it is in the same unit as the basis.</param>
public sealed record PackagedImportResult(
    FoodSearchResultDto Food, string Barcode, string? Brand, string? ImageUrl, string? Ingredients,
    string? Allergens, string? MayContain, bool AllergenInfoMissing,
    IReadOnlyList<AllergyMatch> AllergyMatches, string SourceName, string SourceUrl, DateTimeOffset? SourceUpdatedAt,
    string MeasurementBasis,
    string Basis = "g", bool BasisConfirmed = true,
    IReadOnlyList<string>? MissingNutrients = null, IReadOnlyList<string>? DerivedValues = null,
    FoodPortionDto? Serving = null, IReadOnlyList<string>? Warnings = null);

/// <param name="Allergy">The allergy from the user's profile.</param>
/// <param name="Level">"contains" (declared allergen), "may contain" (traces), "ingredient" (found in the ingredient list) or "unknown" (no allergen information).</param>
public sealed record AllergyMatch(string Allergy, string Level);

/// <summary>
/// Saves an Open Food Facts product into the shared food catalogue (one row per barcode, attributed
/// to Open Food Facts) so it can be logged like any other food. Values are per 100 g or per 100 mL,
/// following the product's own unit, never assuming 1 mL = 1 g. Products without energy and
/// macronutrients are refused rather than guessed; other missing nutrients are stored as unknown,
/// never as zero, and missing allergen data is reported as unknown, never as allergen-free.
/// </summary>
public sealed class PackagedFoodImporter(NutriPathDbContext db, PackagedFoodLookup lookup)
{
    public const string SourceName = "Open Food Facts";
    private const string ServingSource = "Product label via Open Food Facts";

    // Open Food Facts nutriment key → NutriPath micronutrient key. Open Food Facts reports these in grams.
    private static readonly (string Off, string Key)[] Micronutrients =
    [
        ("vitamin-a", "vitaminA"), ("vitamin-b1", "thiamin"), ("vitamin-b2", "riboflavin"), ("vitamin-b6", "vitaminB6"),
        ("vitamin-b9", "folate"), ("vitamin-b12", "vitaminB12"), ("vitamin-c", "vitaminC"), ("vitamin-d", "vitaminD"),
        ("vitamin-e", "vitaminE"), ("vitamin-k", "vitaminK"), ("calcium", "calcium"), ("iron", "iron"),
        ("magnesium", "magnesium"), ("potassium", "potassium"), ("phosphorus", "phosphorus"), ("zinc", "zinc"), ("iodine", "iodine"),
    ];

    public sealed class ImportException(string message, int status) : Exception(message)
    {
        public int Status { get; } = status;
    }

    /// <summary>What the source says about weight versus volume, and whether it actually said.</summary>
    public static (MeasurementBasis Basis, bool Confirmed) InferBasis(PackagedProduct product)
    {
        static MeasurementBasis? FromUnit(string? unit) => unit?.Trim().ToLowerInvariant() switch
        {
            "ml" or "cl" or "dl" or "l" or "fl oz" or "fl. oz" => MeasurementBasis.Volume,
            "g" or "kg" or "mg" or "oz" or "lb" => MeasurementBasis.Mass,
            _ => null,
        };
        if (FromUnit(product.QuantityUnit) is { } fromUnit) return (fromUnit, true);
        if (product.QuantityText is { } text)
        {
            var match = System.Text.RegularExpressions.Regex.Match(text, @"\d\s*(ml|cl|dl|l|fl\.? ?oz|kg|mg|g)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (match.Success && FromUnit(match.Groups[1].Value.Replace(".", "")) is { } fromText) return (fromText, true);
        }
        return (MeasurementBasis.Mass, false);
    }

    public async Task<PackagedImportResult> ImportAsync(Guid userId, string barcode, CancellationToken ct)
    {
        if (!PackagedFoodLookup.IsValidBarcode(barcode))
            throw new ImportException("Enter a valid GTIN barcode.", StatusCodes.Status400BadRequest);
        var (product, rateLimited) = await lookup.FindAsync(barcode, ct);
        if (rateLimited) throw new ImportException("Barcode lookup is busy. Try again shortly.", StatusCodes.Status429TooManyRequests);
        if (product is null)
            throw new ImportException("This product isn't in Open Food Facts yet. You can add it yourself from its label.", StatusCodes.Status404NotFound);

        var n = product.NutrientsPer100;
        decimal? Get(string key) => n.TryGetValue(key, out var v) ? v : null;
        var derived = new List<string>();
        var warnings = new List<string>();
        var calories = Get("energy-kcal");
        if (calories is null && Get("energy-kj") is { } kj)
        {
            calories = kj / 4.184m;
            derived.Add("Energy from kilojoules (kJ ÷ 4.184)");
        }
        var protein = Get("proteins");
        var carbs = Get("carbohydrates");
        var fat = Get("fat");
        if (calories is null || protein is null || carbs is null || fat is null)
            throw new ImportException("Open Food Facts doesn't list enough nutrition for this product (energy, protein, carbs and fat are needed). You can add it from its label.",
                StatusCodes.Status422UnprocessableEntity);
        if (calories > 900 || protein + carbs + fat > 100.5m)
            throw new ImportException("The listed nutrition values for this product look wrong. You can add it from its label.",
                StatusCodes.Status422UnprocessableEntity);

        decimal? sodiumMg = Get("sodium") is { } sodium ? sodium * 1000 : null;
        if (sodiumMg is null && Get("salt") is { } salt)
        {
            sodiumMg = salt * 400;
            derived.Add("Sodium from salt (salt ÷ 2.5)");
        }
        var sugar = Get("sugars");
        if (sugar > carbs + 0.5m)
        {
            warnings.Add("Listed sugars exceed total carbohydrate, so sugars are treated as unknown.");
            sugar = null;
        }
        var saturated = Get("saturated-fat");
        var trans = Get("trans-fat");
        if ((saturated ?? 0) + (trans ?? 0) > fat + 0.5m)
        {
            warnings.Add("Listed saturated and trans fat exceed total fat, so they are treated as unknown.");
            saturated = trans = null;
        }
        var added = Get("added-sugars");
        if (added > (sugar ?? carbs) + 0.5m)
        {
            warnings.Add("Listed added sugars exceed total sugars, so they are treated as unknown.");
            added = null;
        }
        var micros = Micronutrients
            .Where(m => Get(m.Off) is not null)
            .ToDictionary(m => m.Key, m => Get(m.Off)!.Value / NutrientCatalog.GramsPerUnit(NutrientCatalog.Find(m.Key)!.Unit));

        var (basis, basisConfirmed) = InferBasis(product);
        if (!basisConfirmed)
            warnings.Add("Open Food Facts doesn't say whether this product is measured by weight or volume. Values are treated as per 100 g: check the label.");

        var allergens = Readable(product.Allergens);
        var mayContain = Readable(product.MayContain);
        // Unknown unless the source declared something: an empty allergen list isn't proof of none.
        var allergenText = allergens is null && mayContain is null ? null
            : string.Join("; ", new[] { allergens, mayContain is null ? null : "may contain: " + mayContain }.OfType<string>());

        var name = Trim(string.IsNullOrWhiteSpace(product.Brand) || product.Name?.Contains(product.Brand, StringComparison.OrdinalIgnoreCase) == true
            ? product.Name : $"{product.Name} ({product.Brand!.Split(',')[0].Trim()})", 80) ?? $"Packaged product {barcode}";

        // Two people scanning the same new product at once must not create two rows (or fail on the
        // unique index): writes for one barcode are serialised here, and a conflicting insert from
        // another instance is retried as an update.
        var gate = PackagedFoodLookup.WriteGate(barcode);
        await gate.WaitAsync(ct);
        Food food;
        try
        {
            food = await UpsertAsync(barcode, name, product, basis, calories.Value, protein.Value, carbs.Value, fat.Value,
                Get("fiber"), sugar, sodiumMg, saturated, trans, added, micros, allergenText, derived, ct);
        }
        finally
        {
            gate.Release();
        }

        var allergies = await db.UserProfiles.Where(p => p.UserId == userId).Select(p => p.Allergies).SingleOrDefaultAsync(ct) ?? [];
        var dto = await db.Foods.Where(f => f.Id == food.Id).Select(FoodSearchService.ToDto).SingleAsync(ct);
        var basisUnit = MeasurementConversion.BasisUnit(food.Basis);
        var serving = await db.FoodPortions.Where(p => p.FoodId == food.Id && p.CreatedByUserId == null && p.Unit == "serving")
            .Select(p => new FoodPortionDto(p.Id, p.Unit, p.Label, p.Amount, basisUnit, p.Source, false)).FirstOrDefaultAsync(ct);
        var missing = NutrientAmounts.FromFood(food).UnknownCoreKeys.ToList();
        var matches = AllergenMatcher.Match(allergies, allergens, mayContain, product.Ingredients).ToList();
        if (allergenText is null && product.Ingredients is null)
            matches.AddRange(AllergenMatcher.Unknown(allergies, matches));
        return new PackagedImportResult(dto, barcode, product.Brand, product.ImageUrl, product.Ingredients, allergens, mayContain,
            allergenText is null, matches,
            SourceName, product.SourceUrl, product.UpdatedAt,
            basis == MeasurementBasis.Volume ? "Per 100 mL (Open Food Facts)" : "Per 100 g (Open Food Facts)",
            basisUnit, basisConfirmed, missing, derived, serving, warnings);
    }

    private async Task<Food> UpsertAsync(string barcode, string name, PackagedProduct product, MeasurementBasis basis,
        decimal calories, decimal protein, decimal carbs, decimal fat, decimal? fiber, decimal? sugar, decimal? sodiumMg,
        decimal? saturated, decimal? trans, decimal? added, IReadOnlyDictionary<string, decimal> micros, string? allergenText,
        List<string> derived, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var source = await db.DataSources.FirstOrDefaultAsync(d => d.Name == SourceName, ct);
            if (source is null)
            {
                source = new DataSource
                {
                    Name = SourceName, Authority = "Open Food Facts contributors (community-provided)",
                    License = "Open Database License (ODbL) 1.0; images CC BY-SA", Type = DataSourceType.ExternalApi,
                };
                db.DataSources.Add(source);
            }

            var food = await db.Foods.SingleOrDefaultAsync(f => f.DataSourceId == source.Id && f.ExternalId == barcode, ct);
            if (food is null)
            {
                food = new Food { DataSourceId = source.Id, ExternalId = barcode, ImportedAtUtc = DateTime.UtcNow };
                db.Foods.Add(food);
            }
            if (food.IsArchived)
                throw new ImportException("This product has been removed from the NutriPath catalogue by a reviewer.", StatusCodes.Status410Gone);
            // Reviewer-verified rows are never overwritten by community data.
            if (!food.IsVerified)
            {
                food.Name = name;
                food.ServingSizeGrams = 100;
                food.Basis = basis;
                // Stored unrounded: rounding happens only when values are shown.
                food.Calories = calories;
                food.ProteinGrams = protein;
                food.CarbsGrams = carbs;
                food.FatGrams = fat;
                food.FiberGrams = fiber;
                food.SugarGrams = sugar;
                food.SodiumMilligrams = sodiumMg;
                food.SaturatedFatGrams = saturated;
                food.TransFatGrams = trans;
                food.AddedSugarGrams = added;
                food.MicronutrientsJson = NutrientCatalog.WriteMicronutrients(micros);
                food.Allergens = allergenText;
                food.IngredientsText = Trim(product.Ingredients, 4000);
                food.Category ??= "Packaged";
                food.NutrientStatus = derived.Count > 0 ? NutrientDataStatus.Estimated : NutrientDataStatus.SourceReported;
                food.SourceUrl = Trim(product.SourceUrl, 300);
                food.SourceUpdatedAtUtc = product.UpdatedAt?.UtcDateTime;
                food.LastUpdatedAtUtc = DateTime.UtcNow;
                await ReplaceServingAsync(food, product, basis, ct);
            }
            try
            {
                await db.SaveChangesAsync(ct);
                return food;
            }
            catch (DbUpdateException) when (attempt < 2)
            {
                // Another instance inserted this barcode first: drop our pending insert and update theirs.
                db.ChangeTracker.Clear();
            }
        }
    }

    private async Task ReplaceServingAsync(Food food, PackagedProduct product, MeasurementBasis basis, CancellationToken ct)
    {
        var old = await db.FoodPortions.Where(p => p.FoodId == food.Id && p.CreatedByUserId == null && p.Source == ServingSource).ToListAsync(ct);
        db.FoodPortions.RemoveRange(old);
        if (product.ServingQuantity is not (> 0 and <= 5000) || product.ServingQuantityUnit is null) return;
        // Only a serving in the basis unit: a "30 g" serving can't be used for a per-100 mL drink without a density.
        var unit = product.ServingQuantityUnit.Trim().ToLowerInvariant();
        var matchesBasis = basis == MeasurementBasis.Volume ? unit == "ml" : unit == "g";
        if (!matchesBasis) return;
        db.FoodPortions.Add(new FoodPortion
        {
            FoodId = food.Id, Unit = "serving", Amount = product.ServingQuantity.Value, Source = ServingSource,
            Label = Trim(string.IsNullOrWhiteSpace(product.ServingSize) ? $"1 serving ({product.ServingQuantity.Value:0.#} {unit})" : $"1 serving ({product.ServingSize})", 120)!,
        });
    }

    /// <summary>"en:milk,en:soybeans" → "Milk, Soybeans". Plain text is kept as it is.</summary>
    public static string? Readable(string? tags)
    {
        if (string.IsNullOrWhiteSpace(tags)) return null;
        var parts = tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.Contains(':') ? t[(t.IndexOf(':') + 1)..] : t)
            .Select(t => t.Replace('-', ' ').Trim())
            .Where(t => t.Length > 0)
            .Select(t => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(t.ToLowerInvariant()))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return parts.Count == 0 ? null : Trim(string.Join(", ", parts), 300);
    }

    private static decimal Round(decimal value) => Math.Round(value, 1);
    private static string? Trim(string? value, int max) => value is null ? null : value.Length <= max ? value : value[..max];
}

/// <summary>
/// Matches a user's allergies against a product's declared allergens, traces and ingredients, using
/// common names and synonyms (e.g. "Peanuts" matches "groundnut", "Milk" matches "whey"). A match is a
/// warning, and no match is not a guarantee of safety: ingredient lists can be incomplete or in
/// another language.
/// </summary>
public static class AllergenMatcher
{
    private static readonly (string Key, string[] Words)[] Groups =
    [
        ("peanut", ["peanut", "groundnut", "arachis"]),
        ("tree nut", ["tree nut", "almond", "cashew", "hazelnut", "walnut", "pecan", "pistachio", "macadamia", "brazil nut", "nuts"]),
        // Not "butter" or "cream": "peanut butter" and "cream crackers" aren't dairy.
        ("milk", ["milk", "dairy", "lactose", "whey", "casein", "cheese", "ghee", "yoghurt", "yogurt"]),
        ("egg", ["egg", "albumin"]),
        ("soy", ["soy", "soya", "soybean", "soja"]),
        ("wheat", ["wheat", "gluten", "barley", "rye", "spelt", "semolina", "oats"]),
        ("fish", ["fish", "anchovy", "tuna", "sardine", "salmon", "mackerel"]),
        ("shellfish", ["shellfish", "crustacean", "shrimp", "prawn", "crab", "lobster", "mollusc", "mollusk", "squid", "cuttlefish"]),
        ("sesame", ["sesame", "gingelly", "tahini"]),
        ("mustard", ["mustard"]),
        ("celery", ["celery"]),
        ("lupin", ["lupin"]),
        ("sulphite", ["sulphite", "sulfite", "sulphur dioxide", "sulfur dioxide"]),
    ];

    public static IReadOnlyList<AllergyMatch> Match(IEnumerable<string> userAllergies, string? allergens, string? mayContain, string? ingredients)
    {
        var matches = new List<AllergyMatch>();
        foreach (var allergy in userAllergies.Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var words = WordsFor(allergy);
            string? level = Contains(allergens, words) ? "contains"
                : Contains(mayContain, words) ? "may contain"
                : Contains(ingredients, words) ? "ingredient" : null;
            if (level is not null) matches.Add(new AllergyMatch(allergy, level));
        }
        return matches;
    }

    /// <summary>
    /// "unknown" entries for allergies that couldn't be checked because the food has no allergen or
    /// ingredient information. Missing information is never treated as proof of safety.
    /// </summary>
    public static IEnumerable<AllergyMatch> Unknown(IEnumerable<string> userAllergies, IEnumerable<AllergyMatch> alreadyMatched)
    {
        var matched = alreadyMatched.Select(m => m.Allergy).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return userAllergies.Where(a => !string.IsNullOrWhiteSpace(a) && !matched.Contains(a))
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(a => new AllergyMatch(a, "unknown"));
    }

    /// <summary>
    /// Whether any of the texts (a food name, allergen tags, an ingredient list) mentions the
    /// allergy or a known synonym: "dairy" also finds "whey" and "ghee", "nuts" also finds "cashew".
    /// </summary>
    public static bool Mentions(string allergy, params string?[] texts)
    {
        if (string.IsNullOrWhiteSpace(allergy)) return false;
        var words = WordsFor(allergy);
        return texts.Any(t => Contains(t, words));
    }

    private static string[] WordsFor(string allergy)
    {
        var a = allergy.Trim().ToLowerInvariant();
        var group = Groups.FirstOrDefault(g => g.Words.Any(w => a.Contains(w) || w.Contains(Singular(a))));
        return group.Words ?? [Singular(a)];
    }

    private static string Singular(string word) => word.EndsWith("ies") ? word[..^3] + "y" : word.EndsWith('s') && word.Length > 3 ? word[..^1] : word;

    private static bool Contains(string? text, string[] words) =>
        text is not null && words.Any(w => System.Text.RegularExpressions.Regex.IsMatch(text, $@"\b{System.Text.RegularExpressions.Regex.Escape(w)}",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase));
}
