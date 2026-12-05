using Microsoft.EntityFrameworkCore;
using NutriPath.Api.Data;
using NutriPath.Api.DTOs;
using NutriPath.Api.Models;
using NutriPath.Api.Services;
using NutriPath.Api.Services.Nutrition;

namespace NutriPath.Api.Tests;

public class RecipeCalculatorTests
{
    private static Food Food(string name, decimal kcal, decimal protein = 0, decimal carbs = 0, decimal fat = 0,
        decimal? fiber = 0, decimal? sodium = 0, MeasurementBasis basis = MeasurementBasis.Mass, decimal? density = null) => new()
    {
        Name = name, ServingSizeGrams = 100, Calories = kcal, ProteinGrams = protein, CarbsGrams = carbs, FatGrams = fat,
        FiberGrams = fiber, SugarGrams = 0, SodiumMilligrams = sodium, SaturatedFatGrams = 0, TransFatGrams = 0, AddedSugarGrams = 0,
        Basis = basis, DensityGramsPerMl = density, DensitySource = density is null ? null : "test", NutrientStatus = NutrientDataStatus.SourceReported,
    };

    private static IngredientLine Line(int i, Food food, decimal qty, MeasureUnit unit, IReadOnlyCollection<FoodPortion>? portions = null,
        IngredientState state = IngredientState.Unknown, SuppliedMeasure? measured = null) =>
        new(i, food.Name, qty, unit, state, food, portions ?? [], measured);

    [Fact]
    public void TheChickenCurryExampleIsCalculatedDeterministically()
    {
        var chicken = Food("Chicken breast, raw", 120, protein: 22.5m, fat: 2.6m, sodium: 45);
        var coconutMilk = Food("Coconut milk", 197, protein: 2, carbs: 3, fat: 21, basis: MeasurementBasis.Volume);
        var onion = Food("Onion, raw", 40, protein: 1.1m, carbs: 9.3m, fat: 0.1m, fiber: 1.7m, sodium: 4);
        var oil = Food("Coconut oil", 892, fat: 99, density: 0.92m);
        var curryPowder = Food("Curry powder", 325, protein: 14, carbs: 58, fat: 14, fiber: 53, sodium: 52);
        var onionPortion = new FoodPortion { Unit = "piece", Label = "1 medium onion", Amount = 110, Source = "USDA" };

        var calc = RecipeCalculator.Calculate(4, 700,
        [
            Line(0, chicken, 500, MeasureUnit.Gram, state: IngredientState.Raw),
            Line(1, coconutMilk, 200, MeasureUnit.Millilitre),
            Line(2, onion, 2, MeasureUnit.Piece, [onionPortion]),
            Line(3, oil, 2, MeasureUnit.Tablespoon),
            Line(4, curryPowder, 10, MeasureUnit.Gram),
        ]);

        // chicken 600 + coconut milk 394 + onion 88 + oil 892×27.6/100 = 246.192 + curry 32.5
        var expected = 600m + 394m + 88m + 246.192m + 32.5m;
        Assert.True(calc.AllIngredientsResolved);
        Assert.Equal(expected, calc.Totals["calories"].Amount);
        Assert.Equal(expected / 4, calc.PerServing["calories"].Amount!.Value, 10);
        Assert.Equal(expected * 100 / 700, calc.Per100Grams!["calories"].Amount!.Value, 10);
        Assert.Equal(expected * 150 / 700, calc.ForCookedGrams(150)["calories"].Amount!.Value, 10);
        Assert.Equal(expected / 8, calc.ForServings(0.5m)["calories"].Amount!.Value, 10);
        // Coconut milk is per mL with no density, so the raw weight can't be totalled.
        Assert.False(calc.RawWeightComplete);
        Assert.Contains(RecipeCalculator.NoRetentionAssumption, calc.Assumptions);
    }

    [Fact]
    public void AMissingNutrientMakesTheTotalIncompleteNotZero()
    {
        var a = Food("A", 100, fiber: 2);
        var b = Food("B", 100, fiber: null);
        var calc = RecipeCalculator.Calculate(2, null, [Line(0, a, 100, MeasureUnit.Gram), Line(1, b, 50, MeasureUnit.Gram)]);
        Assert.Null(calc.Totals["fiber"].Amount);
        Assert.Equal(2m, calc.Totals["fiber"].KnownAmount);
        Assert.Equal(1, calc.Totals["fiber"].UnknownParts);
        Assert.Equal(150m, calc.Totals["calories"].Amount);
        Assert.Null(calc.Per100Grams); // no cooked weight
    }

    [Fact]
    public void GramsAndMillilitresAreNotInterchangeable()
    {
        var oilNoDensity = Food("Oil", 884, fat: 100);
        var calc = RecipeCalculator.Calculate(1, null, [Line(0, oilNoDensity, 30, MeasureUnit.Millilitre)]);
        var result = Assert.Single(calc.Ingredients);
        Assert.Equal(IngredientStatus.NeedsMeasurement, result.Status);
        Assert.False(calc.AllIngredientsResolved);
        Assert.Null(calc.Totals["calories"].Amount);

        var measured = RecipeCalculator.Calculate(1, null,
            [Line(0, oilNoDensity, 30, MeasureUnit.Millilitre, measured: new SuppliedMeasure(27, MeasureUnit.Gram))]);
        Assert.Equal(884m * 27 / 100, measured.Totals["calories"].Amount);
    }

    [Fact]
    public void DensityConvertsVolumeForPerGramFoods()
    {
        var calc = RecipeCalculator.Calculate(1, null, [Line(0, Food("Honey", 304, carbs: 82, density: 1.42m), 1, MeasureUnit.Tablespoon)]);
        Assert.Equal(15m * 1.42m, calc.Ingredients[0].Amount);
        Assert.Equal(ConversionMethod.Density, calc.Ingredients[0].Method);
    }

    [Fact]
    public void CookedWeightDrivesPer100GramsAndYield()
    {
        var rice = Food("Rice, raw", 360, carbs: 80);
        var calc = RecipeCalculator.Calculate(3, 750, [Line(0, rice, 250, MeasureUnit.Gram, state: IngredientState.Raw)]);
        Assert.Equal(3m, calc.YieldFactor);
        Assert.Equal(900m * 100 / 750, calc.Per100Grams!["calories"].Amount!.Value, 10);
    }

    [Fact]
    public void ACookedWeighingOfARawFoodIsFlagged()
    {
        var calc = RecipeCalculator.Calculate(1, null, [Line(0, Food("Chicken breast, raw", 120), 200, MeasureUnit.Gram, state: IngredientState.Cooked)]);
        Assert.Contains(calc.Ingredients[0].Warnings, w => w.Contains("cooked"));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(-1, null)]
    [InlineData(2, 0)]
    [InlineData(2, -10)]
    public void InvalidServingsAndCookedWeightsAreRejected(decimal servings, int? cooked) =>
        Assert.Throws<ArgumentException>(() =>
            RecipeCalculator.Calculate(servings, cooked, [Line(0, Food("A", 100), 100, MeasureUnit.Gram)]));

    [Fact]
    public void InvalidQuantitiesAreRejected() =>
        Assert.Throws<ArgumentException>(() => RecipeCalculator.Calculate(1, null, [Line(0, Food("A", 100), 0, MeasureUnit.Gram)]));

    [Fact]
    public void PortionsLargerThanTheRecipeAreRejected()
    {
        var calc = RecipeCalculator.Calculate(2, 500, [Line(0, Food("A", 100), 500, MeasureUnit.Gram)]);
        Assert.Throws<ArgumentException>(() => calc.ForServings(3));
        Assert.Throws<ArgumentException>(() => calc.ForCookedGrams(600));
        Assert.Throws<ArgumentException>(() => calc.ForCookedGrams(0));
    }

    [Fact]
    public void AnUnmatchedIngredientLeavesEveryNutrientIncomplete()
    {
        var calc = RecipeCalculator.Calculate(1, null,
            [Line(0, Food("A", 100), 100, MeasureUnit.Gram), new IngredientLine(1, "mystery spice", 5, MeasureUnit.Gram, IngredientState.Unknown, null, [])]);
        Assert.Equal(IngredientStatus.Unmatched, calc.Ingredients[1].Status);
        Assert.Null(calc.Totals["calories"].Amount);
        Assert.Equal(100m, calc.Totals["calories"].KnownAmount);
    }
}

public class RecipeServiceTests
{
    private static (NutriPathDbContext Db, User User, Food Chicken, Food Rice, RecipeService Service) Setup(params string[] allergies)
    {
        var db = TestDb.Create();
        var user = TestDb.AddUser(db, new UserProfile { Allergies = [.. allergies] });
        var chicken = TestDb.AddFood(db, "Chicken, raw", 120, 22, 0, 3, 0, 0, 50);
        var rice = TestDb.AddFood(db, "Rice, raw", 360, 7, 80, 1, 1, 0, 5);
        foreach (var food in new[] { chicken, rice })
            (food.SaturatedFatGrams, food.TransFatGrams, food.AddedSugarGrams) = (0.5m, 0m, 0m);
        db.SaveChanges();
        return (db, user, chicken, rice, new RecipeService(db));
    }

    private static RecipeInput Curry(Food chicken, Food rice, decimal chickenGrams = 500, int? expectedVersion = null) => new(
        "Chicken rice", 4,
        [new RecipeIngredientInput(chicken.Id, "chicken", chickenGrams, "g", "raw"), new RecipeIngredientInput(rice.Id, "rice", 300, "g", "raw")],
        FinalCookedWeightGrams: 1200, ExpectedVersion: expectedVersion);

    [Fact]
    public async Task SavingCalculatesAndVersionsTheRecipe()
    {
        var (db, user, chicken, rice, service) = Setup();
        using var _ = db;
        var saved = await service.CreateAsync(user.Id, Curry(chicken, rice));

        Assert.Equal(1, saved.Version);
        Assert.Equal("complete", saved.Analysis.Completeness);
        var total = saved.Analysis.Total.Single(n => n.Key == "calories");
        Assert.Equal(1680m, total.Value); // 600 + 1080
        Assert.Equal(420m, saved.Analysis.PerServing.Single(n => n.Key == "calories").Value);
        Assert.Equal(140m, saved.Analysis.Per100g!.Single(n => n.Key == "calories").Value);
        Assert.Single(await db.RecipeVersions.ToListAsync());
        Assert.Equal(420m, (await service.ListAsync(user.Id, null)).Single().CaloriesPerServing);

        // A food that doesn't list saturated fat makes the recipe partial, not falsely complete.
        var unlisted = TestDb.AddFood(db, "Dhal", 116, 9, 20, 0.4m);
        var partial = await service.PreviewAsync(user.Id, new RecipeInput("Dhal rice", 2,
            [new RecipeIngredientInput(unlisted.Id, "dhal", 200, "g"), new RecipeIngredientInput(rice.Id, "rice", 100, "g")]));
        Assert.Equal("partial", partial.Completeness);
        Assert.Null(partial.Total.Single(n => n.Key == "saturatedFat").Value);
    }

    [Fact]
    public async Task LoggedMealsKeepTheVersionTheyLogged()
    {
        var (db, user, chicken, rice, service) = Setup();
        using var _ = db;
        var saved = await service.CreateAsync(user.Id, Curry(chicken, rice));
        var date = new DateOnly(2026, 12, 4);

        var logged = await service.LogAsync(user.Id, saved.Id, new LogRecipeRequest("Dinner", date, Servings: 1));
        Assert.Equal(420m, logged.Calories);
        Assert.Equal(300m, logged.QuantityGrams); // one of four servings of 1,200 g
        Assert.Equal(1, logged.RecipeVersion);

        await service.UpdateAsync(user.Id, saved.Id, Curry(chicken, rice, chickenGrams: 1000, expectedVersion: 1));
        var day = await new MealService(db).GetDailyAsync(user.Id, date);
        Assert.Equal(420m, day.TotalCalories); // unchanged by the edit

        var second = await service.LogAsync(user.Id, saved.Id, new LogRecipeRequest("Dinner", date, CookedGrams: 150));
        Assert.Equal(2, second.RecipeVersion);
        Assert.Equal(Math.Round(2280m * 150 / 1200, 1), second.Calories);
        Assert.Equal("Recipe", second.Kind);
    }

    [Fact]
    public async Task HalfAServingIsLogged()
    {
        var (db, user, chicken, rice, service) = Setup();
        using var _ = db;
        var saved = await service.CreateAsync(user.Id, Curry(chicken, rice));
        var half = await service.LogAsync(user.Id, saved.Id, new LogRecipeRequest("Lunch", null, Servings: 0.5m));
        Assert.Equal(210m, half.Calories);
        Assert.Equal(0.5m, half.OriginalQuantity);
        Assert.Equal("serving", half.OriginalUnit);
    }

    [Fact]
    public async Task OtherUsersCantSeeChangeOrLogARecipe()
    {
        var (db, owner, chicken, rice, service) = Setup();
        using var _ = db;
        var other = TestDb.AddUser(db);
        var saved = await service.CreateAsync(owner.Id, Curry(chicken, rice));

        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.GetAsync(other.Id, saved.Id));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.UpdateAsync(other.Id, saved.Id, Curry(chicken, rice, expectedVersion: 1)));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.DeleteAsync(other.Id, saved.Id));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.LogAsync(other.Id, saved.Id, new LogRecipeRequest("Lunch", null, Servings: 1)));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.DuplicateAsync(other.Id, saved.Id));
        Assert.Empty(await service.ListAsync(other.Id, null));
    }

    [Fact]
    public async Task AnotherUsersPrivateFoodCantBeUsedAsAnIngredient()
    {
        var (db, owner, chicken, rice, service) = Setup();
        using var _ = db;
        var other = TestDb.AddUser(db);
        var secret = await new FoodSearchService(db).CreateCustomAsync(other.Id, new CreateFoodRequest("Secret sauce", 100, 1, 20, 1));
        var input = new RecipeInput("Mine", 1, [new RecipeIngredientInput(secret.Id, "sauce", 10, "g")]);
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(owner.Id, input));
    }

    [Fact]
    public async Task AStaleEditIsRejectedInsteadOfOverwriting()
    {
        var (db, user, chicken, rice, service) = Setup();
        using var _ = db;
        var saved = await service.CreateAsync(user.Id, Curry(chicken, rice));
        await service.UpdateAsync(user.Id, saved.Id, Curry(chicken, rice, 600, expectedVersion: 1));
        var conflict = await Assert.ThrowsAsync<RecipeConflictException>(() =>
            service.UpdateAsync(user.Id, saved.Id, Curry(chicken, rice, 700, expectedVersion: 1)));
        Assert.Equal(2, conflict.CurrentVersion);
    }

    [Fact]
    public async Task ConcurrentSavesOfOneVersionCantBothWin()
    {
        var name = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<NutriPathDbContext>().UseInMemoryDatabase(name).Options;
        Guid userId, recipeId;
        Food chicken, rice;
        using (var db = new NutriPathDbContext(options))
        {
            var user = TestDb.AddUser(db);
            chicken = TestDb.AddFood(db, "Chicken, raw", 120);
            rice = TestDb.AddFood(db, "Rice, raw", 360);
            userId = user.Id;
            recipeId = (await new RecipeService(db).CreateAsync(userId, Curry(chicken, rice))).Id;
        }

        using var db1 = new NutriPathDbContext(options);
        using var db2 = new NutriPathDbContext(options);
        // Both load version 1 before either saves.
        await db1.Recipes.Include(r => r.Ingredients).SingleAsync();
        await db2.Recipes.Include(r => r.Ingredients).SingleAsync();
        var outcomes = await Task.WhenAll(
            Try(() => new RecipeService(db1).UpdateAsync(userId, recipeId, Curry(chicken, rice, 600, 1))),
            Try(() => new RecipeService(db2).UpdateAsync(userId, recipeId, Curry(chicken, rice, 700, 1))));
        Assert.Single(outcomes, ok => ok);

        static async Task<bool> Try(Func<Task> action)
        {
            try { await action(); return true; }
            catch (RecipeConflictException) { return false; }
        }
    }

    [Fact]
    public async Task AllergiesAreFlaggedFromIngredientsAndUnknownInfoIsCounted()
    {
        var (db, user, chicken, rice, service) = Setup("Peanuts", "Milk");
        using var _ = db;
        var peanuts = TestDb.AddFood(db, "Peanut butter", 588, 25, 20, 50);
        var yoghurt = TestDb.AddFood(db, "Set yoghurt", 60, 3, 5, 3);
        yoghurt.Allergens = "Milk";
        db.SaveChanges();
        var analysis = await service.PreviewAsync(user.Id, new RecipeInput("Satay", 2,
        [
            new RecipeIngredientInput(peanuts.Id, "peanut butter", 50, "g"),
            new RecipeIngredientInput(yoghurt.Id, "yoghurt", 100, "g"),
            new RecipeIngredientInput(chicken.Id, "chicken", 200, "g"),
        ]));
        Assert.Contains(analysis.AllergyMatches, m => m.Allergy == "Peanuts");
        Assert.Contains(analysis.AllergyMatches, m => m.Allergy == "Milk" && m.Level == "contains");
        Assert.Equal(2, analysis.IngredientsWithoutAllergenInfo); // peanut butter and chicken have no tagged allergen data
    }

    [Fact]
    public async Task IncompleteRecipesCanBeSavedButNotLogged()
    {
        var (db, user, chicken, rice, service) = Setup();
        using var _ = db;
        var saved = await service.CreateAsync(user.Id, new RecipeInput("Draft", 2,
            [new RecipeIngredientInput(chicken.Id, "chicken", 200, "g"), new RecipeIngredientInput(null, "secret spice", 5, "g")]));
        Assert.Equal("incomplete", saved.Analysis.Completeness);
        Assert.Null(saved.Analysis.Total.Single(n => n.Key == "calories").Value);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.LogAsync(user.Id, saved.Id, new LogRecipeRequest("Lunch", null, Servings: 1)));
    }

    [Fact]
    public async Task DeletingKeepsMealHistoryAndDuplicatingCopies()
    {
        var (db, user, chicken, rice, service) = Setup();
        using var _ = db;
        var saved = await service.CreateAsync(user.Id, Curry(chicken, rice));
        var copy = await service.DuplicateAsync(user.Id, saved.Id);
        Assert.Equal("Chicken rice (copy)", copy.Name);
        await service.LogAsync(user.Id, saved.Id, new LogRecipeRequest("Lunch", new DateOnly(2026, 12, 1), Servings: 1));
        await service.DeleteAsync(user.Id, saved.Id);

        Assert.Single(await service.ListAsync(user.Id, null));
        var day = await new MealService(db).GetDailyAsync(user.Id, new DateOnly(2026, 12, 1));
        Assert.Equal("Chicken rice", day.Meals.Single().Items.Single().FoodName);
        Assert.Equal(420m, day.TotalCalories);
    }

    [Fact]
    public async Task AFoodUsedInARecipeCantBeDeleted()
    {
        var (db, user, chicken, rice, service) = Setup();
        using var _ = db;
        var mine = await new FoodSearchService(db).CreateCustomAsync(user.Id, new CreateFoodRequest("Home paste", 100, 2, 15, 3));
        await service.CreateAsync(user.Id, new RecipeInput("Uses paste", 1, [new RecipeIngredientInput(mine.Id, "paste", 20, "g")]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new FoodSearchService(db).DeleteCustomAsync(user.Id, mine.Id));
    }

    [Fact]
    public async Task RecentItemsIncludeFoodsAndRecipes()
    {
        var (db, user, chicken, rice, service) = Setup();
        using var _ = db;
        var saved = await service.CreateAsync(user.Id, Curry(chicken, rice));
        await new MealService(db).LogItemAsync(user.Id, new LogMealItemRequest(rice.Id, 150, "Lunch", null));
        await new MealService(db).LogItemAsync(user.Id, new LogMealItemRequest(rice.Id, 100, "Dinner", null));
        await service.LogAsync(user.Id, saved.Id, new LogRecipeRequest("Dinner", null, Servings: 1));

        var recent = await new MealService(db).GetRecentAsync(user.Id);
        Assert.Equal(2, recent.Count);
        Assert.Equal("Recipe", recent[0].Kind);
        Assert.Equal(2, recent.Single(r => r.FoodId == rice.Id).TimesLogged);
        Assert.Equal(100m, recent.Single(r => r.FoodId == rice.Id).LastQuantity);
    }
}
