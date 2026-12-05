using Microsoft.EntityFrameworkCore;
using NutriPath.Api.Data;
using NutriPath.Api.DTOs;
using NutriPath.Api.Models;
using NutriPath.Api.Services.Nutrition;

namespace NutriPath.Api.Services;

/// <summary>A conversion the user has to help with (e.g. "how much did the 2 onions weigh?").</summary>
public sealed class MeasurementInputRequiredException(string question, string basisUnit) : InvalidOperationException(question)
{
    public string BasisUnit { get; } = basisUnit;
}

public class MealService : IMealService
{
    private readonly NutriPathDbContext _db;

    public MealService(NutriPathDbContext db)
    {
        _db = db;
    }

    public async Task<MealItemResponse> LogItemAsync(Guid userId, LogMealItemRequest request)
    {
        // Only a shared food or the user's own — never another user's private food.
        var food = await _db.Foods.Where(Food.VisibleTo(userId)).FirstOrDefaultAsync(f => f.Id == request.FoodId)
            ?? throw new InvalidOperationException("Food not found.");

        if (!Enum.TryParse<MealType>(request.MealType, ignoreCase: true, out var mealType) || !Enum.IsDefined(mealType))
        {
            throw new InvalidOperationException("Invalid meal type. Use Breakfast, Lunch, Dinner, or Snack.");
        }

        if (food.ServingSizeGrams <= 0)
        {
            throw new InvalidOperationException("This food has no valid serving size and can't be logged.");
        }

        var (amount, original, conversionNote) = await ResolveAmountAsync(userId, food, request);

        var date = request.Date ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var meal = await FindOrCreateMealAsync(userId, date, mealType);

        // Scale the food's per-reference nutrients to the amount eaten. Unknown stays unknown.
        var nutrients = NutrientAmounts.FromFood(food).Scale(amount / food.ServingSizeGrams);
        var mealItem = new MealItem
        {
            MealId = meal.Id,
            Kind = MealItemKind.Food,
            FoodId = food.Id,
            QuantityGrams = amount,
            QuantityUnit = MeasurementConversion.BasisUnit(food.Basis),
            OriginalQuantity = original?.Quantity,
            OriginalUnit = original?.Unit,
            ConversionNote = Trim(conversionNote, 200),
            NameSnapshot = Trim(food.Name, 200),
            SourceSnapshot = Trim(await SourceNameAsync(food), 120),
            NutrientStatusSnapshot = food.NutrientStatus,
        };
        MealSnapshot.Apply(mealItem, nutrients);

        _db.MealItems.Add(mealItem);
        await _db.SaveChangesAsync();

        return MealSnapshot.ToResponse(mealItem, food.Name);
    }

    private async Task<(decimal Amount, (decimal Quantity, string Unit)? Original, string? Note)> ResolveAmountAsync(
        Guid userId, Food food, LogMealItemRequest request)
    {
        // Existing clients send only QuantityGrams: an amount already in the food's basis unit.
        if (request.Unit is null)
        {
            if (request.QuantityGrams <= 0)
                throw new InvalidOperationException("Quantity must be greater than zero.");
            if (request.QuantityGrams > MeasurementConversion.MaxAmount)
                throw new InvalidOperationException("That quantity is too large for one entry.");
            return (request.QuantityGrams, null, null);
        }

        if (!MeasurementConversion.TryParseUnit(request.Unit, out var unit))
            throw new InvalidOperationException("Unknown unit. Use g, kg, ml, l, tsp, tbsp, cup, piece, slice or serving.");
        var quantity = request.Quantity ?? request.QuantityGrams;

        SuppliedMeasure? supplied = null;
        if (request.MeasuredQuantity is { } measured)
        {
            if (!MeasurementConversion.TryParseUnit(request.MeasuredUnit ?? "g", out var measuredUnit))
                throw new InvalidOperationException("Give the measured amount in g, kg, ml or l.");
            supplied = new SuppliedMeasure(measured, measuredUnit);
        }

        var portions = await _db.FoodPortions
            .Where(p => p.FoodId == food.Id && (p.CreatedByUserId == null || p.CreatedByUserId == userId))
            .AsNoTracking().ToListAsync();
        ConversionResult result;
        try
        {
            result = MeasurementConversion.Convert(quantity, unit, food, portions, supplied);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(ex.Message);
        }
        if (result.NeedsInput)
            throw new MeasurementInputRequiredException(result.Question!, result.BasisUnit);

        var note = $"{MeasurementConversion.Format(quantity)} {MeasurementConversion.Code(unit)} → " +
                   $"{MeasurementConversion.Format(Math.Round(result.Amount!.Value, 1))} {result.BasisUnit} ({result.Method}" +
                   (result.Source is null ? ")" : $": {result.Source})");
        return (result.Amount!.Value, (quantity, MeasurementConversion.Code(unit)), note);
    }

    internal async Task<Meal> FindOrCreateMealAsync(Guid userId, DateOnly date, MealType mealType)
    {
        // Find today's meal of this type, or create it.
        var meal = await _db.Meals
            .FirstOrDefaultAsync(m => m.UserId == userId && m.Date == date && m.MealType == mealType);

        if (meal == null)
        {
            meal = new Meal { UserId = userId, Date = date, MealType = mealType };
            _db.Meals.Add(meal);
        }
        return meal;
    }

    private async Task<string> SourceNameAsync(Food food)
    {
        if (food.CreatedByUserId is not null) return "Added by you";
        return food.DataSource?.Name
            ?? await _db.DataSources.Where(d => d.Id == food.DataSourceId).Select(d => d.Name).FirstOrDefaultAsync()
            ?? "Unknown";
    }

    public async Task<DailyMealsResponse> GetDailyAsync(Guid userId, DateOnly date)
    {
        var meals = await _db.Meals
            .Include(m => m.Items).ThenInclude(i => i.Food)
            .Where(m => m.UserId == userId && m.Date == date)
            .ToListAsync();

        var mealGroups = meals.Select(m => new MealGroupResponse(
            m.MealType.ToString(),
            m.Items.OrderBy(i => i.LoggedAtUtc).Select(i => MealSnapshot.ToResponse(i, i.Food?.Name)).ToList(),
            Round(m.Items.Sum(i => i.CaloriesSnapshot))))
            .ToList();

        var allItems = meals.SelectMany(m => m.Items).ToList();

        return new DailyMealsResponse(
            date,
            mealGroups,
            Round(allItems.Sum(i => i.CaloriesSnapshot)),
            Round(allItems.Sum(i => i.ProteinGramsSnapshot)),
            Round(allItems.Sum(i => i.CarbsGramsSnapshot)),
            Round(allItems.Sum(i => i.FatGramsSnapshot)),
            Round(allItems.Sum(i => i.FiberGramsSnapshot)),
            MealSnapshot.IncompleteNutrients(allItems),
            Round(allItems.Sum(i => i.SugarGramsSnapshot)),
            Round(allItems.Sum(i => i.SodiumMilligramsSnapshot)));
    }

    public async Task DeleteItemAsync(Guid userId, Guid mealItemId)
    {
        var item = await _db.MealItems
            .Include(i => i.Meal)
            .FirstOrDefaultAsync(i => i.Id == mealItemId && i.Meal!.UserId == userId)
            ?? throw new InvalidOperationException("Meal item not found.");

        _db.MealItems.Remove(item);
        await _db.SaveChangesAsync();
    }

    public async Task<List<RecentItemDto>> GetRecentAsync(Guid userId, int limit = 20)
    {
        var since = DateTime.UtcNow.AddDays(-30);
        var rows = await _db.MealItems.AsNoTracking()
            .Where(i => i.Meal!.UserId == userId && i.LoggedAtUtc >= since)
            // Only foods still visible to this user and recipes not deleted.
            .Where(i => (i.FoodId != null && !i.Food!.IsArchived && (i.Food.CreatedByUserId == null || i.Food.CreatedByUserId == userId))
                     || (i.RecipeId != null && _db.Recipes.Any(r => r.Id == i.RecipeId && r.OwnerUserId == userId && r.DeletedAtUtc == null)))
            .OrderByDescending(i => i.LoggedAtUtc)
            .Take(300)
            .Select(i => new
            {
                i.Kind, i.FoodId, i.RecipeId, Name = i.NameSnapshot ?? (i.Food != null ? i.Food.Name : "Recipe"),
                i.QuantityGrams, i.QuantityUnit, i.OriginalQuantity, i.OriginalUnit, i.LoggedAtUtc,
            })
            .ToListAsync();
        return rows.GroupBy(r => (r.Kind, r.FoodId, r.RecipeId))
            .Select(g =>
            {
                var last = g.First();
                return new RecentItemDto(last.Kind.ToString(), last.FoodId, last.RecipeId, last.Name, Round(last.QuantityGrams), last.QuantityUnit,
                    last.OriginalUnit == "serving" ? last.OriginalQuantity : null, last.LoggedAtUtc, g.Count());
            })
            .Take(Math.Clamp(limit, 1, 50)).ToList();
    }

    private static decimal Round(decimal value) => Math.Round(value, 1);
    private static string? Trim(string? value, int max) => value is null ? null : value.Length <= max ? value : value[..max];
}

/// <summary>Writes and reads meal-item nutrient snapshots, so foods and recipes are logged the same way.</summary>
public static class MealSnapshot
{
    /// <summary>
    /// Copies scaled nutrients into the snapshot columns. Fibre, sugar and sodium keep the known
    /// amount (0 when unknown) and every unknown core nutrient is listed in UnknownNutrients.
    /// Values are stored unrounded; rounding happens when they are shown.
    /// </summary>
    public static void Apply(MealItem item, NutrientAmounts nutrients)
    {
        item.CaloriesSnapshot = nutrients[NutrientCatalog.Calories] ?? 0;
        item.ProteinGramsSnapshot = nutrients[NutrientCatalog.Protein] ?? 0;
        item.CarbsGramsSnapshot = nutrients[NutrientCatalog.Carbs] ?? 0;
        item.FatGramsSnapshot = nutrients[NutrientCatalog.Fat] ?? 0;
        item.FiberGramsSnapshot = nutrients[NutrientCatalog.Fiber] ?? 0;
        item.SugarGramsSnapshot = nutrients[NutrientCatalog.Sugar] ?? 0;
        item.SodiumMilligramsSnapshot = nutrients[NutrientCatalog.Sodium] ?? 0;
        item.SaturatedFatGramsSnapshot = nutrients[NutrientCatalog.SaturatedFat];
        item.TransFatGramsSnapshot = nutrients[NutrientCatalog.TransFat];
        item.AddedSugarGramsSnapshot = nutrients[NutrientCatalog.AddedSugar];
        var unknown = nutrients.UnknownCoreKeys.ToList();
        item.UnknownNutrients = unknown.Count == 0 ? null : string.Join(',', unknown);
    }

    /// <summary>Like <see cref="Apply(MealItem, NutrientAmounts)"/>, from recipe totals that may be incomplete.</summary>
    public static void Apply(MealItem item, IReadOnlyDictionary<string, NutrientTotal> totals)
    {
        decimal Known(string key) => totals.TryGetValue(key, out var t) ? t.KnownAmount : 0;
        decimal? Complete(string key) => totals.TryGetValue(key, out var t) ? t.Amount : null;
        item.CaloriesSnapshot = Known(NutrientCatalog.Calories);
        item.ProteinGramsSnapshot = Known(NutrientCatalog.Protein);
        item.CarbsGramsSnapshot = Known(NutrientCatalog.Carbs);
        item.FatGramsSnapshot = Known(NutrientCatalog.Fat);
        item.FiberGramsSnapshot = Known(NutrientCatalog.Fiber);
        item.SugarGramsSnapshot = Known(NutrientCatalog.Sugar);
        item.SodiumMilligramsSnapshot = Known(NutrientCatalog.Sodium);
        item.SaturatedFatGramsSnapshot = Complete(NutrientCatalog.SaturatedFat);
        item.TransFatGramsSnapshot = Complete(NutrientCatalog.TransFat);
        item.AddedSugarGramsSnapshot = Complete(NutrientCatalog.AddedSugar);
        var unknown = NutrientCatalog.Core.Select(c => c.Key)
            .Where(k => !totals.TryGetValue(k, out var t) || !t.IsComplete).ToList();
        item.UnknownNutrients = unknown.Count == 0 ? null : string.Join(',', unknown);
    }

    public static IReadOnlyList<string> Unknown(MealItem item) =>
        string.IsNullOrEmpty(item.UnknownNutrients) ? [] : item.UnknownNutrients.Split(',', StringSplitOptions.RemoveEmptyEntries);

    public static IReadOnlyList<string> IncompleteNutrients(IEnumerable<MealItem> items) =>
        items.SelectMany(Unknown).Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList();

    public static MealItemResponse ToResponse(MealItem i, string? liveName) => new(
        i.Id, i.NameSnapshot ?? liveName ?? "Unknown", Math.Round(i.QuantityGrams, 1),
        Math.Round(i.CaloriesSnapshot, 1), Math.Round(i.ProteinGramsSnapshot, 1), Math.Round(i.CarbsGramsSnapshot, 1),
        Math.Round(i.FatGramsSnapshot, 1), Math.Round(i.FiberGramsSnapshot, 1), Math.Round(i.SugarGramsSnapshot, 1),
        Math.Round(i.SodiumMilligramsSnapshot, 1),
        i.QuantityUnit, Unknown(i), i.Kind.ToString(), i.SourceSnapshot, i.NutrientStatusSnapshot?.ToString(),
        i.OriginalQuantity, i.OriginalUnit, i.RecipeId, i.RecipeVersion, i.ConversionNote);
}
