using NutriPath.Api.DTOs;
using NutriPath.Api.Models;
using NutriPath.Api.Services;

namespace NutriPath.Api.Tests;

public class WeeklyScoreCompletenessTests
{
    private static readonly DateOnly Today = new(2026, 12, 5);

    private static async Task LogWeekAsync(Data.NutriPathDbContext db, Guid userId, Food food, int days = 7)
    {
        var meals = new MealService(db);
        for (var i = 0; i < days; i++)
            foreach (var type in new[] { "Breakfast", "Lunch", "Dinner", "Snack" })
                await meals.LogItemAsync(userId, new LogMealItemRequest(food.Id, 100, type, Today.AddDays(-i)));
    }

    [Fact]
    public async Task CompleteDataKeepsTheOriginalOverallAndReportsTheParts()
    {
        using var db = TestDb.Create();
        var user = TestDb.AddUser(db, new() { TargetCalories = 2000, TargetProteinGrams = 90, TargetFiberGrams = 28 });
        await LogWeekAsync(db, user.Id, TestDb.AddFood(db, calories: 500, protein: 25, fiber: 7, sugar: 5, sodium: 300));

        var score = await new WeeklyScoreService(db).GetCurrentWeekScoreAsync(user.Id, Today);

        Assert.Equal(100, score.Overall);
        Assert.Equal(100, score.Quality);
        Assert.Equal(100, score.Consistency);
        Assert.Equal(100, score.Completeness);
        Assert.Equal(WeeklyScoreResponse.CurrentRulesVersion, score.RulesVersion);
        Assert.All(score.Components, c => Assert.False(c.LowConfidence));
        Assert.Contains(score.Notes!, n => n.Contains("not medical"));
    }

    [Fact]
    public async Task AMostlyUnknownNutrientIsLeftOutInsteadOfCountedAsZero()
    {
        using var db = TestDb.Create();
        var user = TestDb.AddUser(db, new() { TargetCalories = 2000, TargetProteinGrams = 90, TargetFiberGrams = 28 });
        var food = TestDb.AddFood(db, calories: 500, protein: 25, fiber: 7, sugar: 5, sodium: 300);
        food.FiberGrams = null; // e.g. a label that doesn't list fibre
        db.SaveChanges();
        await LogWeekAsync(db, user.Id, food);

        var score = await new WeeklyScoreService(db).GetCurrentWeekScoreAsync(user.Id, Today);

        var fibre = score.Components.Single(c => c.Key == "fibre");
        Assert.True(fibre.Excluded);
        Assert.Equal("Not enough data", fibre.Status);
        Assert.Equal(0, fibre.Coverage);
        // Without fibre the remaining components are all 100; the old formula would have given 80.
        Assert.Equal(100, score.Overall);
        Assert.Equal(0, score.Completeness);
        Assert.Contains(score.Notes!, n => n.StartsWith("Fibre was left out"));
    }

    [Fact]
    public async Task APartlyUnknownNutrientIsScoredButMarkedAsALowerBound()
    {
        using var db = TestDb.Create();
        var user = TestDb.AddUser(db, new() { TargetCalories = 2000, TargetProteinGrams = 90, TargetFiberGrams = 28 });
        var known = TestDb.AddFood(db, name: "Known", calories: 500, protein: 25, fiber: 7, sugar: 5, sodium: 300);
        var noSodium = TestDb.AddFood(db, name: "No sodium", calories: 500, protein: 25, fiber: 7, sugar: 5, sodium: 300);
        noSodium.SodiumMilligrams = null;
        db.SaveChanges();
        var meals = new MealService(db);
        for (var i = 0; i < 7; i++)
        {
            foreach (var type in new[] { "Breakfast", "Lunch", "Dinner" })
                await meals.LogItemAsync(user.Id, new LogMealItemRequest(known.Id, 100, type, Today.AddDays(-i)));
            await meals.LogItemAsync(user.Id, new LogMealItemRequest(noSodium.Id, 100, "Snack", Today.AddDays(-i)));
        }

        var score = await new WeeklyScoreService(db).GetCurrentWeekScoreAsync(user.Id, Today);

        var sodium = score.Components.Single(c => c.Key == "sodium");
        Assert.True(sodium.LowConfidence);
        Assert.False(sodium.Excluded);
        Assert.Equal(75, sodium.Coverage);
        Assert.Contains("at least", sodium.Note);
        Assert.Equal(75, score.Completeness);
    }

    [Theory]
    [InlineData("Dairy", "Whey protein bar")]
    [InlineData("Milk", "Rice cooked in ghee")]
    [InlineData("Eggs", "Egg, whole, raw")]
    [InlineData("Tree nuts", "Cashew curry")]
    [InlineData("Peanuts", "Groundnut toffee")]
    [InlineData("Sesame", "Gingelly oil")]
    public void AllergySynonymsAreRecognisedInFoodNames(string allergy, string name) =>
        Assert.True(AllergenMatcher.Mentions(allergy, name, null, null));

    [Fact]
    public void AllergiesAreFoundInIngredientListsButNotInUnrelatedFoods()
    {
        Assert.True(AllergenMatcher.Mentions("Soy", "Veggie sausage", null, "water, soya protein, salt"));
        Assert.False(AllergenMatcher.Mentions("Milk", "Peanut butter", null, "peanuts, salt"));
        Assert.False(AllergenMatcher.Mentions("", "Anything"));
    }
}
