using System.Globalization;
using Microsoft.EntityFrameworkCore;
using NutriPath.Api.Data;
using NutriPath.Api.DTOs;
using NutriPath.Api.Models;

namespace NutriPath.Api.Services;

/// <summary>A scanned product turned into a loggable food, plus what it means for this user's allergies.</summary>
public sealed record PackagedImportResult(
    FoodSearchResultDto Food, string Barcode, string? Brand, string? ImageUrl, string? Ingredients,
    string? Allergens, string? MayContain, bool AllergenInfoMissing,
    IReadOnlyList<AllergyMatch> AllergyMatches, string SourceName, string SourceUrl, DateTimeOffset? SourceUpdatedAt,
    string MeasurementBasis);

/// <param name="Allergy">The allergy from the user's profile.</param>
/// <param name="Level">"contains" (declared allergen), "may contain" (traces) or "ingredient" (found in the ingredient list).</param>
public sealed record AllergyMatch(string Allergy, string Level);

/// <summary>
/// Saves an Open Food Facts product into the shared food catalogue (one row per barcode, attributed
/// to Open Food Facts) so it can be logged like any other food. Values are per 100 g or 100 mL, as
/// Open Food Facts normalises them. Products without energy and macronutrients are refused rather
/// than guessed, and missing allergen data is reported as unknown, never as allergen-free.
/// </summary>
public sealed class PackagedFoodImporter(NutriPathDbContext db, PackagedFoodLookup lookup)
{
    public const string SourceName = "Open Food Facts";

    public sealed class ImportException(string message, int status) : Exception(message)
    {
        public int Status { get; } = status;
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
        var calories = Get("energy-kcal") ?? (Get("energy-kj") is { } kj ? Math.Round(kj / 4.184m, 1) : null);
        var protein = Get("proteins");
        var carbs = Get("carbohydrates");
        var fat = Get("fat");
        if (calories is null || protein is null || carbs is null || fat is null)
            throw new ImportException("Open Food Facts doesn't list enough nutrition for this product (energy, protein, carbs and fat are needed). You can add it from its label.",
                StatusCodes.Status422UnprocessableEntity);
        if (calories > 900 || protein + carbs + fat > 100.5m)
            throw new ImportException("The listed nutrition values for this product look wrong. You can add it from its label.",
                StatusCodes.Status422UnprocessableEntity);
        var sodiumMg = Get("sodium") is { } sodium ? sodium * 1000 : Get("salt") is { } salt ? salt * 400 : 0;
        var sugar = Math.Min(Get("sugars") ?? 0, carbs.Value);

        var allergens = Readable(product.Allergens);
        var mayContain = Readable(product.MayContain);
        // Unknown unless the source declared something: an empty allergen list isn't proof of none.
        var allergenText = allergens is null && mayContain is null ? null
            : string.Join("; ", new[] { allergens, mayContain is null ? null : "may contain: " + mayContain }.OfType<string>());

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

        var name = Trim(string.IsNullOrWhiteSpace(product.Brand) || product.Name?.Contains(product.Brand, StringComparison.OrdinalIgnoreCase) == true
            ? product.Name : $"{product.Name} ({product.Brand!.Split(',')[0].Trim()})", 80) ?? $"Packaged product {barcode}";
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
            food.Calories = Round(calories.Value);
            food.ProteinGrams = Round(protein.Value);
            food.CarbsGrams = Round(carbs.Value);
            food.FatGrams = Round(fat.Value);
            food.FiberGrams = Round(Get("fiber") ?? 0);
            food.SugarGrams = Round(sugar);
            food.SodiumMilligrams = Math.Round(sodiumMg, 0);
            food.Allergens = allergenText;
            food.Category ??= "Packaged";
            food.LastUpdatedAtUtc = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);

        var allergies = await db.UserProfiles.Where(p => p.UserId == userId).Select(p => p.Allergies).SingleOrDefaultAsync(ct) ?? [];
        var dto = new FoodSearchResultDto(food.Id, food.Name, food.ServingSizeGrams, food.Calories, food.ProteinGrams, food.CarbsGrams,
            food.FatGrams, food.FiberGrams, food.SugarGrams, food.SodiumMilligrams, SourceName);
        return new PackagedImportResult(dto, barcode, product.Brand, product.ImageUrl, product.Ingredients, allergens, mayContain,
            allergenText is null, AllergenMatcher.Match(allergies, allergens, mayContain, product.Ingredients),
            SourceName, product.SourceUrl, product.UpdatedAt, product.MeasurementBasis);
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
