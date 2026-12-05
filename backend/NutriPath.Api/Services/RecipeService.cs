using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NutriPath.Api.Data;
using NutriPath.Api.DTOs;
using NutriPath.Api.Models;
using NutriPath.Api.Services.Nutrition;

namespace NutriPath.Api.Services;

/// <summary>Someone else saved the recipe since it was loaded.</summary>
public sealed class RecipeConflictException(int currentVersion)
    : InvalidOperationException("This recipe was changed elsewhere. Reload it and try again.")
{
    public int CurrentVersion { get; } = currentVersion;
}

/// <summary>
/// Owner-scoped recipes: create, edit (versioned), duplicate, delete, analyse and log. Every number
/// comes from <see cref="RecipeCalculator"/>; a user can only see, use or change their own recipes,
/// and only use foods they're allowed to see.
/// </summary>
public sealed class RecipeService(NutriPathDbContext db)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ---------- Reading ----------

    public async Task<List<RecipeSummaryDto>> ListAsync(Guid userId, string? query)
    {
        var recipes = db.Recipes.AsNoTracking().Where(r => r.OwnerUserId == userId && r.DeletedAtUtc == null);
        if (!string.IsNullOrWhiteSpace(query))
        {
            var q = query.Trim().ToLower();
            recipes = recipes.Where(r => r.Name.ToLower().Contains(q));
        }
        return await recipes.OrderByDescending(r => r.UpdatedAtUtc).Take(100)
            .Select(r => new RecipeSummaryDto(r.Id, r.Name, r.Category, r.Servings,
                r.CachedCaloriesPerServing, r.CachedCompleteness, r.Version, r.UpdatedAtUtc, r.ImageUrl, r.Source))
            .ToListAsync();
    }

    public async Task<RecipeDetailDto> GetAsync(Guid userId, Guid recipeId)
    {
        var recipe = await LoadOwnedAsync(userId, recipeId, tracking: false);
        var inputs = recipe.Ingredients.OrderBy(i => i.Position).Select(ToInput).ToList();
        var analysis = await AnalyzeAsync(userId, recipe.Servings, recipe.FinalCookedWeightGrams, inputs);
        return ToDetail(recipe, inputs, analysis);
    }

    public async Task<List<RecipeVersionDto>> VersionsAsync(Guid userId, Guid recipeId)
    {
        await LoadOwnedAsync(userId, recipeId, tracking: false);
        var versions = await db.RecipeVersions.AsNoTracking().Where(v => v.RecipeId == recipeId)
            .OrderByDescending(v => v.Version).ToListAsync();
        return versions.Select(v =>
        {
            var snap = ReadSnapshot(v.SnapshotJson);
            var calories = snap.Totals.GetValueOrDefault(NutrientCatalog.Calories);
            return new RecipeVersionDto(v.Version, v.CreatedAtUtc, calories is { UnknownParts: 0 } ? Math.Round(calories.KnownAmount, 1) : null,
                snap.AllIngredientsResolved);
        }).ToList();
    }

    /// <summary>Calculates a recipe without saving it (the builder's live preview).</summary>
    public async Task<RecipeAnalysisDto> PreviewAsync(Guid userId, RecipeInput input)
    {
        ValidateInput(input);
        return await AnalyzeAsync(userId, input.Servings, input.FinalCookedWeightGrams, input.Ingredients);
    }

    /// <summary>Nutrition for an amount of the saved recipe (its latest version).</summary>
    public async Task<RecipePortionDto> PortionAsync(Guid userId, Guid recipeId, decimal? servings, decimal? cookedGrams)
    {
        var recipe = await LoadOwnedAsync(userId, recipeId, tracking: false);
        var (calc, version) = await LatestCalculationAsync(recipe);
        var totals = Portion(calc, servings, cookedGrams);
        return new RecipePortionDto(cookedGrams is not null ? "grams" : "servings", (cookedGrams ?? servings)!.Value, version,
            Present(totals));
    }

    // ---------- Writing ----------

    public async Task<RecipeDetailDto> CreateAsync(Guid userId, RecipeInput input)
    {
        ValidateInput(input);
        var recipe = new Recipe { OwnerUserId = userId };
        Apply(recipe, input);
        var analysis = await SaveVersionAsync(userId, recipe, input, isNew: true);
        return ToDetail(recipe, input.Ingredients, analysis);
    }

    public async Task<RecipeDetailDto> UpdateAsync(Guid userId, Guid recipeId, RecipeInput input)
    {
        ValidateInput(input);
        var recipe = await LoadOwnedAsync(userId, recipeId, tracking: true);
        if (input.ExpectedVersion is not { } expected)
            throw new ArgumentException("Send the version you edited (expectedVersion).");
        if (expected != recipe.Version)
            throw new RecipeConflictException(recipe.Version);

        db.RecipeIngredients.RemoveRange(recipe.Ingredients);
        recipe.Ingredients.Clear();
        Apply(recipe, input);
        recipe.Version++;
        recipe.UpdatedAtUtc = DateTime.UtcNow;
        try
        {
            var analysis = await SaveVersionAsync(userId, recipe, input, isNew: false);
            return ToDetail(recipe, input.Ingredients, analysis);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another save of the same version won the race.
            throw new RecipeConflictException(expected + 1);
        }
        catch (DbUpdateException) when (db.Database.IsRelational())
        {
            // The unique (RecipeId, Version) index caught a parallel save.
            throw new RecipeConflictException(expected + 1);
        }
    }

    public async Task<RecipeDetailDto> DuplicateAsync(Guid userId, Guid recipeId)
    {
        var source = await GetAsync(userId, recipeId);
        var name = source.Name.Length > 110 ? source.Name[..110] : source.Name;
        return await CreateAsync(userId, new RecipeInput($"{name} (copy)", source.Servings, source.Ingredients.ToList(),
            source.FinalCookedWeightGrams, source.Description, source.ImageUrl, source.Category, source.PreparationMethod,
            source.DietaryTags.ToList(), source.Source));
    }

    public async Task DeleteAsync(Guid userId, Guid recipeId)
    {
        var recipe = await LoadOwnedAsync(userId, recipeId, tracking: true);
        // Soft delete: meals that logged it keep their snapshot and link.
        recipe.DeletedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Logs a portion of the recipe's latest version into a meal. The nutrients are copied from
    /// that version, so editing the recipe later never changes this entry.
    /// </summary>
    public async Task<MealItemResponse> LogAsync(Guid userId, Guid recipeId, LogRecipeRequest request)
    {
        if ((request.Servings is null) == (request.CookedGrams is null))
            throw new ArgumentException("Give either servings or a cooked weight in grams.");
        if (!Enum.TryParse<MealType>(request.MealType, ignoreCase: true, out var mealType) || !Enum.IsDefined(mealType))
            throw new ArgumentException("Invalid meal type. Use Breakfast, Lunch, Dinner, or Snack.");

        var recipe = await LoadOwnedAsync(userId, recipeId, tracking: false);
        var (calc, version) = await LatestCalculationAsync(recipe);
        if (!calc.AllIngredientsResolved)
            throw new InvalidOperationException("Match and measure every ingredient before logging this recipe.");
        var totals = Portion(calc, request.Servings, request.CookedGrams);

        var date = request.Date ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var meal = await db.Meals.FirstOrDefaultAsync(m => m.UserId == userId && m.Date == date && m.MealType == mealType);
        if (meal is null)
        {
            meal = new Meal { UserId = userId, Date = date, MealType = mealType };
            db.Meals.Add(meal);
        }

        decimal amount;
        string unit;
        if (request.CookedGrams is { } grams)
        {
            amount = grams;
            unit = "g";
        }
        else if (calc.FinalCookedWeightGrams is { } cooked)
        {
            amount = request.Servings!.Value * cooked / calc.Servings;
            unit = "g";
        }
        else
        {
            amount = request.Servings!.Value;
            unit = "serving";
        }

        var item = new MealItem
        {
            MealId = meal.Id,
            Kind = MealItemKind.Recipe,
            RecipeId = recipe.Id,
            RecipeVersion = version,
            QuantityGrams = amount,
            QuantityUnit = unit,
            OriginalQuantity = request.Servings ?? request.CookedGrams,
            OriginalUnit = request.Servings is not null ? "serving" : "g",
            ConversionNote = request.Servings is { } s
                ? $"{MeasurementConversion.Format(s)} of {MeasurementConversion.Format(calc.Servings)} servings (recipe version {version})"
                : $"{MeasurementConversion.Format(request.CookedGrams!.Value)} g of {MeasurementConversion.Format(calc.FinalCookedWeightGrams!.Value)} g cooked (recipe version {version})",
            NameSnapshot = recipe.Name,
            SourceSnapshot = "Your recipe (calculated from ingredients)",
            NutrientStatusSnapshot = NutrientDataStatus.Estimated,
        };
        MealSnapshot.Apply(item, totals);
        db.MealItems.Add(item);
        // The meal (if new) and the item are saved together: both or neither.
        await db.SaveChangesAsync();
        return MealSnapshot.ToResponse(item, recipe.Name);
    }

    // ---------- Internals ----------

    private async Task<Recipe> LoadOwnedAsync(Guid userId, Guid recipeId, bool tracking)
    {
        var query = db.Recipes.Include(r => r.Ingredients).Where(r => r.Id == recipeId && r.OwnerUserId == userId && r.DeletedAtUtc == null);
        if (!tracking) query = query.AsNoTracking();
        // Another user's recipe is indistinguishable from a missing one.
        return await query.SingleOrDefaultAsync() ?? throw new KeyNotFoundException("Recipe not found.");
    }

    private async Task<(RecipeCalculation Calc, int Version)> LatestCalculationAsync(Recipe recipe)
    {
        var version = await db.RecipeVersions.AsNoTracking().Where(v => v.RecipeId == recipe.Id && v.Version == recipe.Version)
            .SingleOrDefaultAsync() ?? throw new InvalidOperationException("This recipe has no saved calculation.");
        var snap = ReadSnapshot(version.SnapshotJson);
        var totals = snap.Totals.ToDictionary(kv => kv.Key, kv => new NutrientTotal(kv.Key, kv.Value.KnownAmount, kv.Value.KnownParts, kv.Value.UnknownParts));
        var calc = new RecipeCalculation(
            snap.Ingredients.Select(i => new IngredientResult(i.Position, i.Name, i.FoodId, i.FoodName, null, i.Quantity, i.Unit,
                IngredientState.Unknown, Enum.Parse<IngredientStatus>(i.Status), i.Amount, i.BasisUnit, null, null, null, null,
                new NutrientAmounts([]), null, [])).ToList(),
            totals, snap.Servings, snap.FinalCookedWeightGrams, snap.RawWeightGrams, snap.RawWeightGrams is not null, [], []);
        return (calc, version.Version);
    }

    private static IReadOnlyDictionary<string, NutrientTotal> Portion(RecipeCalculation calc, decimal? servings, decimal? cookedGrams)
    {
        if ((servings is null) == (cookedGrams is null))
            throw new ArgumentException("Give either servings or a cooked weight in grams.");
        return servings is { } s ? calc.ForServings(s) : calc.ForCookedGrams(cookedGrams!.Value);
    }

    private async Task<RecipeAnalysisDto> SaveVersionAsync(Guid userId, Recipe recipe, RecipeInput input, bool isNew)
    {
        var (calc, foods) = await CalculateAsync(userId, input.Servings, input.FinalCookedWeightGrams, input.Ingredients);
        var analysis = await ToAnalysisAsync(userId, calc, foods);

        foreach (var (line, index) in input.Ingredients.Select((l, i) => (l, i)))
        {
            var result = calc.Ingredients[index];
            recipe.Ingredients.Add(new RecipeIngredient
            {
                RecipeId = recipe.Id,
                Position = index,
                FoodId = line.FoodId,
                Name = line.Name.Trim(),
                Quantity = line.Quantity,
                Unit = result.Unit,
                State = ParseState(line.State),
                MeasuredQuantity = line.MeasuredQuantity,
                MeasuredUnit = line.MeasuredQuantity is null ? null : line.MeasuredUnit ?? "g",
                NormalizedAmount = result.Amount,
                NormalizedUnit = result.BasisUnit,
                ConversionMethod = result.Method?.ToString(),
                ConversionSource = Trim(result.ConversionSource, 300),
                Note = Trim(line.Note?.Trim(), 200),
            });
        }
        foreach (var ingredient in recipe.Ingredients) db.Entry(ingredient).State = EntityState.Added;

        var calories = NutrientMath.Scale(calc.Totals, 1m / calc.Servings)[NutrientCatalog.Calories];
        recipe.CachedCaloriesPerServing = calories.IsComplete ? Math.Round(calories.KnownAmount, 1) : null;
        recipe.CachedCompleteness = analysis.Completeness;

        db.RecipeVersions.Add(new RecipeVersion
        {
            RecipeId = recipe.Id, Version = recipe.Version, SnapshotJson = WriteSnapshot(recipe, calc),
        });
        if (isNew) db.Recipes.Add(recipe);

        // Recipe, ingredients and the version snapshot are one save: all or nothing.
        await db.SaveChangesAsync();
        return analysis;
    }

    private async Task<RecipeAnalysisDto> AnalyzeAsync(Guid userId, decimal servings, decimal? cooked, IReadOnlyList<RecipeIngredientInput> ingredients)
    {
        var (calc, foods) = await CalculateAsync(userId, servings, cooked, ingredients);
        return await ToAnalysisAsync(userId, calc, foods);
    }

    private async Task<(RecipeCalculation Calc, Dictionary<Guid, Food> Foods)> CalculateAsync(
        Guid userId, decimal servings, decimal? cooked, IReadOnlyList<RecipeIngredientInput> ingredients)
    {
        var ids = ingredients.Where(i => i.FoodId is not null).Select(i => i.FoodId!.Value).Distinct().ToList();
        var foods = await db.Foods.AsNoTracking()
            .Where(Food.VisibleTo(userId)).Where(f => ids.Contains(f.Id)).ToDictionaryAsync(f => f.Id);
        var sourceIds = foods.Values.Select(f => f.DataSourceId).Distinct().ToList();
        var sourceNames = await db.DataSources.AsNoTracking().Where(d => sourceIds.Contains(d.Id))
            .ToDictionaryAsync(d => d.Id, d => d.Name);
        var missing = ingredients.FirstOrDefault(i => i.FoodId is { } id && !foods.ContainsKey(id));
        if (missing is not null)
            throw new ArgumentException($"\"{missing.Name}\" refers to a food you can't use. Choose it again from search.");
        var portions = (await db.FoodPortions.AsNoTracking()
                .Where(p => ids.Contains(p.FoodId) && (p.CreatedByUserId == null || p.CreatedByUserId == userId)).ToListAsync())
            .GroupBy(p => p.FoodId).ToDictionary(g => g.Key, g => (IReadOnlyCollection<FoodPortion>)g.ToList());

        var lines = ingredients.Select((input, index) =>
        {
            if (!MeasurementConversion.TryParseUnit(input.Unit, out var unit))
                throw new ArgumentException($"\"{input.Name}\": unknown unit \"{input.Unit}\". Use g, kg, ml, l, tsp, tbsp, cup, piece, slice or serving.");
            SuppliedMeasure? measured = null;
            if (input.MeasuredQuantity is { } mq)
            {
                if (!MeasurementConversion.TryParseUnit(input.MeasuredUnit ?? "g", out var mu) || MeasurementConversion.IsCount(mu))
                    throw new ArgumentException($"\"{input.Name}\": give the measured amount in g, kg, ml or l.");
                measured = new SuppliedMeasure(mq, mu);
            }
            var food = input.FoodId is { } id ? foods[id] : null;
            var source = food is null ? null : food.CreatedByUserId is not null ? "Added by you" : sourceNames.GetValueOrDefault(food.DataSourceId);
            return new IngredientLine(index, input.Name.Trim(), input.Quantity, unit, ParseState(input.State), food,
                food is null ? [] : portions.GetValueOrDefault(food.Id, []), measured, source);
        }).ToList();

        return (RecipeCalculator.Calculate(servings, cooked, lines), foods);
    }

    private async Task<RecipeAnalysisDto> ToAnalysisAsync(Guid userId, RecipeCalculation calc, IReadOnlyDictionary<Guid, Food> foods)
    {
        var allergies = await db.UserProfiles.AsNoTracking().Where(p => p.UserId == userId).Select(p => p.Allergies).SingleOrDefaultAsync() ?? [];
        var ingredientDtos = new List<IngredientAnalysisDto>();
        var recipeMatches = new List<AllergyMatch>();
        var withoutInfo = 0;
        foreach (var r in calc.Ingredients)
        {
            var food = r.FoodId is { } id ? foods.GetValueOrDefault(id) : null;
            var (declared, mayContain) = SplitAllergens(food?.Allergens);
            // The ingredient's own name and the food's name and ingredient list are checked too,
            // so "peanut sauce" is caught even when the food row has no allergen tags.
            var text = string.Join(", ", new[] { r.Name, food?.Name, food?.IngredientsText }.OfType<string>());
            var matches = AllergenMatcher.Match(allergies, declared, mayContain, text);
            var infoMissing = food is null || (food.Allergens is null && food.IngredientsText is null);
            if (infoMissing) withoutInfo++;
            recipeMatches.AddRange(matches);

            ingredientDtos.Add(new IngredientAnalysisDto(r.Position, r.Name, r.FoodId, r.FoodName, r.SourceName, r.Quantity, r.Unit,
                r.State.ToString().ToLowerInvariant(), r.Status.ToString(),
                r.Amount is { } a ? Math.Round(a, 1) : null, r.BasisUnit, r.Grams is { } g ? Math.Round(g, 1) : null,
                r.Method?.ToString(), r.ConversionSource, r.Question, r.NutrientStatus?.ToString(),
                r.Nutrients[NutrientCatalog.Calories] is { } kcal ? NutrientMath.Present(kcal, NutrientCatalog.Calories) : null,
                r.Status == IngredientStatus.Calculated ? r.Nutrients.UnknownCoreKeys.ToList() : NutrientCatalog.Core.Select(c => c.Key).ToList(),
                r.Warnings, matches, infoMissing));
        }

        var anyUnknown = calc.Totals.Values.Any(t => NutrientCatalog.Find(t.Key)!.Core && !t.IsComplete);
        var completeness = !calc.AllIngredientsResolved ? "incomplete" : anyUnknown ? "partial" : "complete";
        var strongest = recipeMatches.GroupBy(m => m.Allergy, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(m => m.Level switch { "contains" => 0, "ingredient" => 1, "may contain" => 2, _ => 3 }).First()).ToList();

        return new RecipeAnalysisDto(ingredientDtos, calc.Servings, calc.FinalCookedWeightGrams,
            calc.RawWeightGrams is { } raw ? Math.Round(raw, 1) : null,
            calc.YieldFactor is { } y ? Math.Round(y, 3) : null,
            calc.AllIngredientsResolved, completeness,
            Present(calc.Totals), Present(calc.PerServing), calc.Per100Grams is { } per100 ? Present(per100) : null,
            calc.Warnings, calc.Assumptions, strongest, withoutInfo);
    }

    /// <summary>"Gluten; may contain: Milk, Peanuts" → ("Gluten", "Milk, Peanuts").</summary>
    public static (string? Declared, string? MayContain) SplitAllergens(string? allergens)
    {
        if (string.IsNullOrWhiteSpace(allergens)) return (null, null);
        var index = allergens.IndexOf("may contain:", StringComparison.OrdinalIgnoreCase);
        if (index < 0) return (allergens, null);
        var declared = allergens[..index].Trim().TrimEnd(';').Trim();
        return (declared.Length == 0 ? null : declared, allergens[(index + "may contain:".Length)..].Trim());
    }

    public static List<NutrientValueDto> Present(IReadOnlyDictionary<string, NutrientTotal> totals) =>
        NutrientCatalog.All.Where(d => totals.ContainsKey(d.Key) && (d.Core || totals[d.Key].KnownParts > 0))
            .Select(d =>
            {
                var t = totals[d.Key];
                var known = NutrientMath.Present(t.KnownAmount, d.Key);
                return new NutrientValueDto(d.Key, d.Label, d.Unit, t.IsComplete ? known : null, known, t.IsComplete, t.UnknownParts);
            }).ToList();

    private static void ValidateInput(RecipeInput input)
    {
        var name = (input.Name ?? "").Trim();
        if (name.Length is < 2 or > 120) throw new ArgumentException("Recipe name must be 2 to 120 characters.");
        if (RecipeCalculator.ValidateHeader(input.Servings, input.FinalCookedWeightGrams, input.Ingredients?.Count ?? 0) is { } problem)
            throw new ArgumentException(problem);
        if (input.Description is { Length: > 1000 }) throw new ArgumentException("Description is too long (max 1,000 characters).");
        if (input.PreparationMethod is { Length: > 4000 }) throw new ArgumentException("Method is too long (max 4,000 characters).");
        if (input.Category is { Length: > 60 }) throw new ArgumentException("Category is too long.");
        if (input.ImageUrl is { } url && (url.Length > 500 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("The image must be an https link.");
        if (input.DietaryTags is { } tags && (tags.Count > 10 || tags.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > 30)))
            throw new ArgumentException("Use up to 10 dietary tags of up to 30 characters.");
        foreach (var ingredient in input.Ingredients!)
        {
            var ingredientName = (ingredient.Name ?? "").Trim();
            if (ingredientName.Length is < 1 or > 120) throw new ArgumentException("Each ingredient needs a name of up to 120 characters.");
            if (ingredient.Note is { Length: > 200 }) throw new ArgumentException($"\"{ingredientName}\": note is too long.");
            if (ingredient.State is not (null or "" or "raw" or "cooked" or "unknown"))
                throw new ArgumentException($"\"{ingredientName}\": state must be raw, cooked or unknown.");
        }
    }

    private static void Apply(Recipe recipe, RecipeInput input)
    {
        recipe.Name = input.Name.Trim();
        recipe.Description = Blank(input.Description);
        recipe.ImageUrl = Blank(input.ImageUrl);
        recipe.Category = Blank(input.Category);
        recipe.PreparationMethod = Blank(input.PreparationMethod);
        recipe.Servings = input.Servings;
        recipe.FinalCookedWeightGrams = input.FinalCookedWeightGrams;
        recipe.DietaryTags = input.DietaryTags?.Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        recipe.Source = input.Source is "ai-assisted" ? "ai-assisted" : "manual";
    }

    private static RecipeIngredientInput ToInput(RecipeIngredient i) => new(
        i.FoodId, i.Name, i.Quantity, i.Unit, i.State.ToString().ToLowerInvariant(), i.MeasuredQuantity, i.MeasuredUnit, i.Note);

    private static RecipeDetailDto ToDetail(Recipe r, IReadOnlyList<RecipeIngredientInput> ingredients, RecipeAnalysisDto analysis) => new(
        r.Id, r.Name, r.Description, r.ImageUrl, r.Category, r.PreparationMethod, r.Servings, r.FinalCookedWeightGrams,
        r.DietaryTags, r.Source, r.Version, r.CreatedAtUtc, r.UpdatedAtUtc, ingredients, analysis);

    private static IngredientState ParseState(string? state) => state?.Trim().ToLowerInvariant() switch
    {
        "raw" => IngredientState.Raw,
        "cooked" => IngredientState.Cooked,
        _ => IngredientState.Unknown,
    };

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string? Trim(string? value, int max) => value is null ? null : value.Length <= max ? value : value[..max];

    // ---------- Version snapshots ----------

    private sealed record SnapshotTotal(decimal KnownAmount, int KnownParts, int UnknownParts);
    private sealed record SnapshotIngredient(int Position, string Name, Guid? FoodId, string? FoodName, string? Source,
        decimal Quantity, string Unit, string Status, decimal? Amount, string? BasisUnit, string? Method, string? ConversionSource,
        string? NutrientStatus);
    private sealed record Snapshot(string Name, decimal Servings, decimal? FinalCookedWeightGrams, decimal? RawWeightGrams,
        bool AllIngredientsResolved, List<SnapshotIngredient> Ingredients, Dictionary<string, SnapshotTotal> Totals,
        List<string> Assumptions, DateTime CalculatedAtUtc);

    private static string WriteSnapshot(Recipe recipe, RecipeCalculation calc) => JsonSerializer.Serialize(new Snapshot(
        recipe.Name, calc.Servings, calc.FinalCookedWeightGrams, calc.RawWeightGrams, calc.AllIngredientsResolved,
        calc.Ingredients.Select(i => new SnapshotIngredient(i.Position, i.Name, i.FoodId, i.FoodName, i.SourceName, i.Quantity, i.Unit,
            i.Status.ToString(), i.Amount, i.BasisUnit, i.Method?.ToString(), i.ConversionSource, i.NutrientStatus?.ToString())).ToList(),
        calc.Totals.ToDictionary(kv => kv.Key, kv => new SnapshotTotal(kv.Value.KnownAmount, kv.Value.KnownParts, kv.Value.UnknownParts)),
        calc.Assumptions.ToList(), DateTime.UtcNow), Json);

    private static Snapshot ReadSnapshot(string json) =>
        JsonSerializer.Deserialize<Snapshot>(json, Json) ?? throw new InvalidOperationException("Unreadable recipe version.");
}
