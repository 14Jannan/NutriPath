using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using NutriPath.Api.Data;
using NutriPath.Api.DTOs;
using NutriPath.Api.Models;

namespace NutriPath.Api.Services;

public class FoodSearchService : IFoodSearchService
{
    public const string UserFoodsSourceName = "Added by users";

    private readonly NutriPathDbContext _db;

    public FoodSearchService(NutriPathDbContext db)
    {
        _db = db;
    }

    public async Task<List<FoodSearchResultDto>> SearchAsync(Guid userId, string query, int page, int pageSize)
    {
        // EF.Functions.ILike is Postgres-specific: case-insensitive LIKE,
        // so searching "rice" matches "Rice", "RICE", "Fried rice", etc.
        // Plain C# .Contains() would translate to a case-SENSITIVE SQL
        // LIKE on Postgres by default — a real, easy-to-miss gotcha.
        var results = await _db.Foods
            .Where(Food.VisibleTo(userId))
            .Where(f => EF.Functions.ILike(f.Name, SearchPatterns.Contains(query), SearchPatterns.EscapeCharacter))
            // The user's own foods first (they added them for a reason), then
            // names that START with the query ("Rice, white, cooked" before
            // "Crackers, rice"), then shorter, more general names.
            .OrderBy(f => f.CreatedByUserId == null ? 1 : 0)
            .ThenBy(f => EF.Functions.ILike(f.Name, SearchPatterns.StartsWith(query), SearchPatterns.EscapeCharacter) ? 0 : 1)
            .ThenBy(f => f.Name.Length)
            .ThenBy(f => f.Name)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(ToDto)
            .ToListAsync();

        return results;
    }

    public async Task<FoodSearchResultDto?> GetByIdAsync(Guid userId, Guid foodId)
    {
        return await _db.Foods
            .Where(Food.VisibleTo(userId))
            .Where(f => f.Id == foodId)
            .Select(ToDto)
            .FirstOrDefaultAsync();
    }

    public async Task<FoodSearchResultDto> CreateCustomAsync(Guid userId, CreateFoodRequest request)
    {
        var name = (request.Name ?? string.Empty).Trim();
        Validate(name, request);

        var nameLower = name.ToLower();
        if (await _db.Foods.AnyAsync(f => f.CreatedByUserId == userId && f.Name.ToLower() == nameLower))
            throw new ArgumentException($"You already added a food called \"{name}\".");

        var source = await GetOrCreateUserFoodsSourceAsync();
        var food = new Food
        {
            DataSourceId = source.Id,
            ExternalId = Guid.NewGuid().ToString(), // unique per source, as the index requires
            CreatedByUserId = userId,
            ServingSizeGrams = 100,
        };
        Apply(food, name, request);
        _db.Foods.Add(food);
        SetServingPortion(food, userId, request);
        await _db.SaveChangesAsync();

        return (await GetByIdAsync(userId, food.Id))!;
    }

    public async Task<FoodSearchResultDto> UpdateCustomAsync(Guid userId, Guid foodId, CreateFoodRequest request)
    {
        // Only the owner's own foods; shared catalog foods can't be edited.
        var food = await _db.Foods.FirstOrDefaultAsync(f => f.Id == foodId && f.CreatedByUserId == userId)
            ?? throw new KeyNotFoundException("Food not found.");

        var name = (request.Name ?? string.Empty).Trim();
        Validate(name, request);

        var nameLower = name.ToLower();
        if (await _db.Foods.AnyAsync(f => f.CreatedByUserId == userId && f.Id != foodId && f.Name.ToLower() == nameLower))
            throw new ArgumentException($"You already added a food called \"{name}\".");

        // Meals already logged with this food keep their numbers: each
        // MealItem stores a snapshot, so past days' totals never change.
        Apply(food, name, request);
        food.LastUpdatedAtUtc = DateTime.UtcNow;
        var oldServing = await _db.FoodPortions.Where(p => p.FoodId == food.Id && p.CreatedByUserId == userId && p.Unit == "serving").ToListAsync();
        _db.FoodPortions.RemoveRange(oldServing);
        SetServingPortion(food, userId, request);
        await _db.SaveChangesAsync();

        return (await GetByIdAsync(userId, food.Id))!;
    }

    public async Task DeleteCustomAsync(Guid userId, Guid foodId)
    {
        var food = await _db.Foods.FirstOrDefaultAsync(f => f.Id == foodId && f.CreatedByUserId == userId)
            ?? throw new KeyNotFoundException("Food not found.");

        // Deleting would also delete logged meals that use it (and change
        // past days' totals), so a food that's in the log stays.
        if (await _db.MealItems.AnyAsync(i => i.FoodId == foodId))
            throw new InvalidOperationException("This food is in your meal log, so it can't be deleted. Remove it from your log first.");
        if (await _db.RecipeIngredients.AnyAsync(i => i.FoodId == foodId))
            throw new InvalidOperationException("This food is used in one of your recipes, so it can't be deleted. Remove it from the recipe first.");

        _db.Foods.Remove(food);
        await _db.SaveChangesAsync();
    }

    public static Models.MeasurementBasis ParseBasis(string? basis) => basis?.Trim().ToLowerInvariant() switch
    {
        null or "" or "g" or "gram" or "grams" or "mass" => Models.MeasurementBasis.Mass,
        "ml" or "millilitre" or "milliliter" or "volume" => Models.MeasurementBasis.Volume,
        _ => throw new ArgumentException("Basis must be \"g\" (per 100 g) or \"ml\" (per 100 mL)."),
    };

    // Values the label doesn't give stay null (unknown); an entered 0 stays 0.
    private static void Apply(Food food, string name, CreateFoodRequest r)
    {
        food.Name = name;
        food.Basis = ParseBasis(r.Basis);
        food.Calories = r.Calories;
        food.ProteinGrams = r.ProteinGrams;
        food.CarbsGrams = r.CarbsGrams;
        food.FatGrams = r.FatGrams;
        food.FiberGrams = r.FiberGrams;
        food.SugarGrams = r.SugarGrams;
        food.SodiumMilligrams = r.SodiumMilligrams;
        food.SaturatedFatGrams = r.SaturatedFatGrams;
        food.TransFatGrams = r.TransFatGrams;
        food.AddedSugarGrams = r.AddedSugarGrams;
        food.Allergens = string.IsNullOrWhiteSpace(r.Allergens) ? null : r.Allergens.Trim();
        food.NutrientStatus = NutrientDataStatus.UserEntered;
    }

    private void SetServingPortion(Food food, Guid userId, CreateFoodRequest r)
    {
        if (r.ServingAmount is not { } amount) return;
        _db.FoodPortions.Add(new FoodPortion
        {
            FoodId = food.Id, Unit = "serving", Amount = amount, CreatedByUserId = userId, Source = "Product label (entered by you)",
            Label = string.IsNullOrWhiteSpace(r.ServingLabel) ? "1 serving" : r.ServingLabel.Trim()[..Math.Min(r.ServingLabel.Trim().Length, 120)],
        });
    }

    /// <summary>Portions of a food this user may use: shared reference portions and their own.</summary>
    public async Task<List<FoodPortionDto>> GetPortionsAsync(Guid userId, Guid foodId)
    {
        var food = await _db.Foods.Where(Food.VisibleTo(userId)).Where(f => f.Id == foodId)
            .Select(f => new { f.Basis }).FirstOrDefaultAsync() ?? throw new KeyNotFoundException("Food not found.");
        var unit = food.Basis == Models.MeasurementBasis.Volume ? "ml" : "g";
        return await _db.FoodPortions.Where(p => p.FoodId == foodId && (p.CreatedByUserId == null || p.CreatedByUserId == userId))
            .OrderBy(p => p.Unit).ThenBy(p => p.Amount)
            .Select(p => new FoodPortionDto(p.Id, p.Unit, p.Label, p.Amount, unit, p.Source, p.CreatedByUserId != null))
            .ToListAsync();
    }

    /// <summary>Saves a portion the user weighed (e.g. "1 medium onion = 110 g"), private to them.</summary>
    public async Task<FoodPortionDto> AddPortionAsync(Guid userId, Guid foodId, CreateFoodPortionRequest request)
    {
        var food = await _db.Foods.Where(Food.VisibleTo(userId)).FirstOrDefaultAsync(f => f.Id == foodId)
            ?? throw new KeyNotFoundException("Food not found.");
        if (!Nutrition.MeasurementConversion.TryParseUnit(request.Unit, out var unit) || Nutrition.MeasurementConversion.IsMass(unit))
            throw new ArgumentException("A portion is for a piece, slice, serving, cup, tbsp, tsp, ml or l.");
        if (request.Amount is <= 0 or > 5000) throw new ArgumentException("A portion must weigh more than 0 and at most 5,000 g or mL.");
        var label = (request.Label ?? "").Trim();
        if (label.Length is < 1 or > 120) throw new ArgumentException("Describe the portion in up to 120 characters, e.g. \"1 medium onion\".");
        var portion = new FoodPortion
        {
            FoodId = food.Id, Unit = Nutrition.MeasurementConversion.Code(unit), Label = label, Amount = request.Amount,
            Source = "Weighed by you", CreatedByUserId = userId,
        };
        _db.FoodPortions.Add(portion);
        await _db.SaveChangesAsync();
        return new FoodPortionDto(portion.Id, portion.Unit, portion.Label, portion.Amount,
            food.Basis == Models.MeasurementBasis.Volume ? "ml" : "g", portion.Source, true);
    }

    /// <summary>
    /// Plausibility checks, so user-added values are at least physically
    /// possible. They're still unverified, which is why custom foods stay
    /// private to the person who added them.
    /// </summary>
    private static void Validate(string name, CreateFoodRequest r)
    {
        if (name.Length is < 2 or > 80) throw new ArgumentException("Name must be 2 to 80 characters.");

        var values = new[] { r.Calories, r.ProteinGrams, r.CarbsGrams, r.FatGrams, r.FiberGrams ?? 0, r.SugarGrams ?? 0, r.SodiumMilligrams ?? 0,
            r.SaturatedFatGrams ?? 0, r.TransFatGrams ?? 0, r.AddedSugarGrams ?? 0 };
        if (values.Any(v => v < 0)) throw new ArgumentException("Values can't be negative.");
        ParseBasis(r.Basis);
        if ((r.SaturatedFatGrams ?? 0) + (r.TransFatGrams ?? 0) > r.FatGrams + 0.05m)
            throw new ArgumentException("Saturated and trans fat can't be more than total fat.");
        if (r.AddedSugarGrams is { } added && r.SugarGrams is { } total && added > total + 0.05m)
            throw new ArgumentException("Added sugars can't be more than total sugars.");
        if ((r.AddedSugarGrams ?? 0) > r.CarbsGrams) throw new ArgumentException("Added sugars can't be more than total carbs.");
        if (r.ServingAmount is <= 0 or > 5000) throw new ArgumentException("A serving must be more than 0 and at most 5,000 g or mL.");
        if (r.Allergens is { Length: > 300 }) throw new ArgumentException("The allergen list is too long.");

        // Per 100 g: nothing exceeds pure fat's 900 kcal, and the macros
        // can't weigh more than the 100 g they're part of.
        if (r.Calories > 900) throw new ArgumentException("Calories can't be more than 900 per 100 g.");
        if (r.ProteinGrams + r.CarbsGrams + r.FatGrams > 100)
            throw new ArgumentException("Protein, carbs and fat together can't be more than 100 g per 100 g.");
        if ((r.SugarGrams ?? 0) > r.CarbsGrams) throw new ArgumentException("Sugar can't be more than total carbs.");
        if ((r.FiberGrams ?? 0) > 100) throw new ArgumentException("Fibre can't be more than 100 g per 100 g.");
        if ((r.SodiumMilligrams ?? 0) > 40000) throw new ArgumentException("Sodium can't be more than 40,000 mg per 100 g.");

        // Calories come from protein and carbs (4 kcal/g) and fat (9 kcal/g).
        // A generous tolerance allows for label rounding and fibre, but
        // catches typos like 30 kcal for a food with 50 g of fat.
        var expected = 4 * (r.ProteinGrams + r.CarbsGrams) + 9 * r.FatGrams;
        var tolerance = Math.Max(40m, expected * 0.35m);
        if (Math.Abs(r.Calories - expected) > tolerance)
            throw new ArgumentException(
                $"Calories don't match the protein, carbs and fat (those add up to about {Math.Round(expected)} kcal). Please check the values.");
    }

    private async Task<DataSource> GetOrCreateUserFoodsSourceAsync()
    {
        var existing = await _db.DataSources.FirstOrDefaultAsync(d => d.Name == UserFoodsSourceName);
        if (existing != null) return existing;

        var created = new DataSource
        {
            Name = UserFoodsSourceName,
            Authority = "Entered by the user; not independently verified",
            License = "Private to the user who added it",
            Type = DataSourceType.ManualSeed,
        };
        _db.DataSources.Add(created);
        await _db.SaveChangesAsync();
        return created;
    }

    // An expression (not a method) so EF translates it to SQL: only the
    // needed columns are selected and DataSource.Name becomes a JOIN,
    // with no Include required. Only the owner ever sees a custom food,
    // so it's always labelled "Added by you".
    public static readonly Expression<Func<Food, FoodSearchResultDto>> ToDto = f => new FoodSearchResultDto(
        f.Id, f.Name, f.ServingSizeGrams, f.Calories, f.ProteinGrams,
        f.CarbsGrams, f.FatGrams, f.FiberGrams, f.SugarGrams, f.SodiumMilligrams,
        f.CreatedByUserId != null ? "Added by you" : f.DataSource != null ? f.DataSource.Name : "Unknown",
        f.CreatedByUserId != null,
        f.Basis == Models.MeasurementBasis.Volume ? "ml" : "g",
        f.NutrientStatus.ToString(),
        f.SaturatedFatGrams, f.TransFatGrams, f.AddedSugarGrams, f.SourceUrl, f.Allergens);
}
