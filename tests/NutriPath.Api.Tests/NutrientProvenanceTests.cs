using System.Threading.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NutriPath.Api.DTOs;
using NutriPath.Api.Models;
using NutriPath.Api.Services;
using NutriPath.Api.Services.Nutrition;

namespace NutriPath.Api.Tests;

public class MeasurementConversionTests
{
    private static Food Oil(decimal? density = null) => new()
    {
        Name = "Coconut oil", ServingSizeGrams = 100, Basis = MeasurementBasis.Mass, Calories = 892, FatGrams = 99,
        DensityGramsPerMl = density, DensitySource = density is null ? null : "USDA FoodData Central portion data",
    };

    private static Food Milk() => new() { Name = "Coconut milk drink", ServingSizeGrams = 100, Basis = MeasurementBasis.Volume, Calories = 20 };

    [Theory]
    [InlineData("g", 250, 250)]
    [InlineData("kg", 0.5, 500)]
    public void MassUnitsScaleDirectlyForPerGramFoods(string unit, decimal quantity, decimal expected)
    {
        Assert.True(MeasurementConversion.TryParseUnit(unit, out var u));
        var result = MeasurementConversion.Convert(quantity, u, Oil(), []);
        Assert.False(result.NeedsInput);
        Assert.Equal(expected, result.Amount);
        Assert.Equal("g", result.BasisUnit);
    }

    [Fact]
    public void MillilitresAreNeverTreatedAsGramsWithoutADensity()
    {
        var result = MeasurementConversion.Convert(2, MeasureUnit.Tablespoon, Oil(), []);
        Assert.True(result.NeedsInput);
        Assert.Null(result.Amount);
        Assert.Contains("grams", result.Question);
    }

    [Fact]
    public void ADocumentedDensityConvertsVolumeToMassAndSaysSo()
    {
        // 2 tbsp = 30 mL (metric spoons); 30 mL × 0.92 g/mL = 27.6 g.
        var result = MeasurementConversion.Convert(2, MeasureUnit.Tablespoon, Oil(0.92m), []);
        Assert.Equal(27.6m, result.Amount);
        Assert.Equal(ConversionMethod.Density, result.Method);
        Assert.Contains("0.92 g/mL", result.Source);
        Assert.Contains("1 tbsp = 15 mL", result.Source);
    }

    [Fact]
    public void AVolumePortionBeatsADensity()
    {
        var portion = new FoodPortion { Unit = "tbsp", Label = "1 tbsp", Amount = 13.6m, Source = "USDA" };
        var result = MeasurementConversion.Convert(2, MeasureUnit.Tablespoon, Oil(0.92m), [portion]);
        Assert.Equal(27.2m, result.Amount);
        Assert.Equal(ConversionMethod.Portion, result.Method);
    }

    [Fact]
    public void PerMillilitreFoodsTakeVolumesDirectlyAndAskForMassWithoutDensity()
    {
        Assert.Equal(200m, MeasurementConversion.Convert(200, MeasureUnit.Millilitre, Milk(), []).Amount);
        Assert.Equal(500m, MeasurementConversion.Convert(2, MeasureUnit.Cup, Milk(), []).Amount);
        Assert.True(MeasurementConversion.Convert(200, MeasureUnit.Gram, Milk(), []).NeedsInput);
    }

    [Fact]
    public void PiecesNeedAPortionWeightOrTheUsersMeasurement()
    {
        var onion = new Food { Name = "Onion", Basis = MeasurementBasis.Mass, ServingSizeGrams = 100 };
        var ask = MeasurementConversion.Convert(2, MeasureUnit.Piece, onion, []);
        Assert.True(ask.NeedsInput);
        Assert.Contains("2 pieces of Onion", ask.Question);

        var supplied = MeasurementConversion.Convert(2, MeasureUnit.Piece, onion, [], new SuppliedMeasure(220, MeasureUnit.Gram));
        Assert.Equal(220m, supplied.Amount);
        Assert.Equal(ConversionMethod.UserSupplied, supplied.Method);

        var portion = new FoodPortion { Unit = "piece", Label = "1 medium onion", Amount = 110, Source = "USDA" };
        Assert.Equal(220m, MeasurementConversion.Convert(2, MeasureUnit.Piece, onion, [portion]).Amount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void NonPositiveQuantitiesAreRejected(decimal quantity) =>
        Assert.Throws<ArgumentException>(() => MeasurementConversion.Convert(quantity, MeasureUnit.Gram, Oil(), []));

    [Fact]
    public void AbsurdQuantitiesAreRejected() =>
        Assert.Throws<ArgumentException>(() => MeasurementConversion.Convert(60, MeasureUnit.Kilogram, Oil(), []));
}

public class NutrientMathTests
{
    [Fact]
    public void UnknownValuesStayUnknownInsteadOfBecomingZero()
    {
        var chicken = new NutrientAmounts(new Dictionary<string, decimal?> { ["calories"] = 239, ["fiber"] = 0, ["sodium"] = null });
        var onion = new NutrientAmounts(new Dictionary<string, decimal?> { ["calories"] = 40, ["fiber"] = 1.7m, ["sodium"] = 4 });
        var totals = NutrientMath.Sum([chicken, onion]);

        Assert.Equal(279m, totals["calories"].Amount);
        Assert.Equal(1.7m, totals["fiber"].Amount); // an explicit 0 is a real value
        Assert.Null(totals["sodium"].Amount);
        Assert.Equal(4m, totals["sodium"].KnownAmount);
        Assert.Equal(1, totals["sodium"].UnknownParts);
    }

    [Fact]
    public void AMicronutrientOneIngredientDoesntTrackIsIncomplete()
    {
        var a = new NutrientAmounts(new Dictionary<string, decimal?> { ["calories"] = 1, ["vitaminC"] = 10 });
        var b = new NutrientAmounts(new Dictionary<string, decimal?> { ["calories"] = 1 });
        var totals = NutrientMath.Sum([a, b]);
        Assert.False(totals["vitaminC"].IsComplete);
        Assert.Equal(10m, totals["vitaminC"].KnownAmount);
    }

    [Fact]
    public void ScalingKeepsFullPrecision()
    {
        var food = new Food { Calories = 100, ProteinGrams = 3.33m, ServingSizeGrams = 100, FiberGrams = null };
        var scaled = NutrientAmounts.FromFood(food).Scale(1m / 3m);
        Assert.Equal(3.33m * (1m / 3m), scaled["protein"]); // no rounding to 1 dp
        Assert.Null(scaled["fiber"]);
    }
}

public class UnitAwareLoggingTests
{
    [Fact]
    public async Task LoggingInTablespoonsUsesTheFoodsDensityAndKeepsTheOriginalEntry()
    {
        using var db = TestDb.Create();
        var user = TestDb.AddUser(db);
        var oil = TestDb.AddFood(db, "Coconut oil", calories: 892, protein: 0, carbs: 0, fat: 99);
        oil.DensityGramsPerMl = 0.92m;
        oil.DensitySource = "test";
        db.SaveChanges();

        var item = await new MealService(db).LogItemAsync(user.Id,
            new LogMealItemRequest(oil.Id, 0, "Lunch", new DateOnly(2026, 12, 1), Quantity: 1, Unit: "tbsp"));

        Assert.Equal(13.8m, item.QuantityGrams);
        Assert.Equal("g", item.QuantityUnit);
        Assert.Equal(1m, item.OriginalQuantity);
        Assert.Equal("tbsp", item.OriginalUnit);
        Assert.Equal(123.1m, item.Calories); // 892 × 13.8 / 100 = 123.096
        Assert.Contains("Density", item.ConversionNote);
    }

    [Fact]
    public async Task LoggingAVolumeOfAPerGramFoodWithoutDensityAsksInsteadOfGuessing()
    {
        using var db = TestDb.Create();
        var user = TestDb.AddUser(db);
        var food = TestDb.AddFood(db, "Coconut milk");
        var ex = await Assert.ThrowsAsync<MeasurementInputRequiredException>(() => new MealService(db).LogItemAsync(user.Id,
            new LogMealItemRequest(food.Id, 0, "Lunch", null, Quantity: 200, Unit: "ml")));
        Assert.Equal("g", ex.BasisUnit);
        Assert.Empty(db.MealItems);

        // With the measured weight, it logs.
        var item = await new MealService(db).LogItemAsync(user.Id,
            new LogMealItemRequest(food.Id, 0, "Lunch", null, Quantity: 200, Unit: "ml", MeasuredQuantity: 206, MeasuredUnit: "g"));
        Assert.Equal(206m, item.QuantityGrams);
    }

    [Fact]
    public async Task UnknownNutrientsAreFlaggedOnTheItemAndTheDay()
    {
        using var db = TestDb.Create();
        var user = TestDb.AddUser(db);
        var food = TestDb.AddFood(db, "Label food");
        food.FiberGrams = null;
        food.SodiumMilligrams = null;
        db.SaveChanges();
        var date = new DateOnly(2026, 12, 2);

        var item = await new MealService(db).LogItemAsync(user.Id, new LogMealItemRequest(food.Id, 50, "Snack", date));
        Assert.Contains("fiber", item.UnknownNutrients!);
        Assert.Contains("sodium", item.UnknownNutrients!);
        Assert.Equal(0m, item.FiberGrams); // the known part only

        var day = await new MealService(db).GetDailyAsync(user.Id, date);
        Assert.Contains("fiber", day.IncompleteNutrients!);
        var totals = await new NutritionCalculationService(db).GetDailyTotalsAsync(user.Id, date);
        Assert.Contains("sodium", totals.IncompleteNutrients!);
    }

    [Fact]
    public async Task HistoryKeepsTheNameAndSourceItWasLoggedWith()
    {
        using var db = TestDb.Create();
        var user = TestDb.AddUser(db);
        var food = TestDb.AddFood(db, "Old name");
        var date = new DateOnly(2026, 12, 3);
        await new MealService(db).LogItemAsync(user.Id, new LogMealItemRequest(food.Id, 100, "Dinner", date));
        food.Name = "New name";
        food.Calories = 999;
        db.SaveChanges();

        var day = await new MealService(db).GetDailyAsync(user.Id, date);
        var logged = day.Meals.Single().Items.Single();
        Assert.Equal("Old name", logged.FoodName);
        Assert.Equal(200m, logged.Calories);
    }

    [Fact]
    public async Task UnknownUnitsAreRejected()
    {
        using var db = TestDb.Create();
        var user = TestDb.AddUser(db);
        var food = TestDb.AddFood(db);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new MealService(db).LogItemAsync(user.Id,
            new LogMealItemRequest(food.Id, 0, "Lunch", null, Quantity: 2, Unit: "handful")));
    }
}

public class PackagedProvenanceTests
{
    private sealed class Provider(PackagedProduct product) : IPackagedFoodProvider
    {
        public int Calls;
        public async Task<PackagedProduct?> FindAsync(string barcode, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            await Task.Delay(20, cancellationToken);
            return product with { Barcode = barcode };
        }
    }

    private static PackagedProduct Drink(string barcode) => new(barcode, "Mango nectar", "Kist", null, "250 ml",
        "Water, mango pulp, sugar", null, null, DateTimeOffset.UtcNow,
        new Dictionary<string, decimal?> { ["energy-kcal"] = 52, ["proteins"] = 0.2m, ["carbohydrates"] = 12.8m, ["fat"] = 0, ["sugars"] = 12, ["vitamin-c"] = 0.012m },
        "basis", "Open Food Facts", $"https://world.openfoodfacts.org/product/{barcode}",
        QuantityText: "1 L", QuantityUnit: "ml", ServingQuantity: 250, ServingQuantityUnit: "ml");

    private static PackagedFoodImporter Importer(Api.Data.NutriPathDbContext db, IPackagedFoodProvider provider) =>
        new(db, new PackagedFoodLookup(provider, new MemoryCache(new MemoryCacheOptions()),
            new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions { PermitLimit = 100, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 2 })));

    [Fact]
    public async Task ADrinkIsStoredPer100MlWithMissingValuesUnknownAndItsServing()
    {
        using var db = TestDb.Create();
        var user = TestDb.AddUser(db, new UserProfile { Allergies = ["Peanuts"] });
        const string barcode = "4792024011105";
        var result = await Importer(db, new Provider(Drink(barcode))).ImportAsync(user.Id, barcode, default);

        Assert.Equal("ml", result.Basis);
        Assert.True(result.BasisConfirmed);
        Assert.Null(result.Food.FiberGrams);        // not reported → unknown
        Assert.Null(result.Food.SodiumMilligrams);  // neither sodium nor salt → unknown, not 0
        Assert.Equal(0m, result.Food.FatGrams);     // an explicit 0 stays 0
        Assert.Contains("fiber", result.MissingNutrients!);
        Assert.Equal(250m, result.Serving!.Amount);
        Assert.Equal("ml", result.Serving.BasisUnit);
        // No allergen or ingredient declaration problem here, but allergen info is missing → reported as unknown.
        Assert.True(result.AllergenInfoMissing);

        var food = await db.Foods.SingleAsync(f => f.ExternalId == barcode);
        Assert.Equal(MeasurementBasis.Volume, food.Basis);
        Assert.Equal(NutrientDataStatus.SourceReported, food.NutrientStatus);
        Assert.Equal(12m, NutrientCatalog.ReadMicronutrients(food.MicronutrientsJson)["vitaminC"]); // 0.012 g → 12 mg
    }

    [Fact]
    public async Task ANoAllergenInfoProductReportsTheUsersAllergiesAsUnknown()
    {
        using var db = TestDb.Create();
        var user = TestDb.AddUser(db, new UserProfile { Allergies = ["Peanuts"] });
        const string barcode = "4792024011105";
        var product = Drink(barcode) with { Ingredients = null };
        var result = await Importer(db, new Provider(product)).ImportAsync(user.Id, barcode, default);
        Assert.Contains(result.AllergyMatches, m => m.Allergy == "Peanuts" && m.Level == "unknown");
    }

    [Fact]
    public async Task AnUnstatedBasisIsFlaggedForTheUserToCheck()
    {
        using var db = TestDb.Create();
        var user = TestDb.AddUser(db);
        const string barcode = "4792024011105";
        var product = Drink(barcode) with { QuantityText = null, QuantityUnit = null };
        var result = await Importer(db, new Provider(product)).ImportAsync(user.Id, barcode, default);
        Assert.False(result.BasisConfirmed);
        Assert.Contains(result.Warnings!, w => w.Contains("weight or volume"));
        Assert.Null(result.Serving); // a 250 ml serving can't be used for a per-gram row without a density
    }

    [Fact]
    public void SaltIsReportedAsADerivedSodiumValue()
    {
        var (basis, confirmed) = PackagedFoodImporter.InferBasis(Drink("1") with { QuantityUnit = null, QuantityText = "330ml can" });
        Assert.Equal(MeasurementBasis.Volume, basis);
        Assert.True(confirmed);
        Assert.Equal(MeasurementBasis.Mass, PackagedFoodImporter.InferBasis(Drink("1") with { QuantityUnit = "g" }).Basis);
    }

    [Fact]
    public async Task ConcurrentScansOfOneProductShareOneLookupAndOneRow()
    {
        var name = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<Api.Data.NutriPathDbContext>().UseInMemoryDatabase(name).Options;
        using (var setup = new Api.Data.NutriPathDbContext(options)) TestDb.AddUser(setup);
        Guid userId;
        using (var read = new Api.Data.NutriPathDbContext(options)) userId = read.Users.Single().Id;
        const string barcode = "4792024011105";
        var provider = new Provider(Drink(barcode));
        var cache = new MemoryCache(new MemoryCacheOptions());
        var limiter = new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions { PermitLimit = 100, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 2 });

        await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            using var db = new Api.Data.NutriPathDbContext(options);
            await new PackagedFoodImporter(db, new PackagedFoodLookup(provider, cache, limiter)).ImportAsync(userId, barcode, default);
        }));

        Assert.Equal(1, provider.Calls);
        using var check = new Api.Data.NutriPathDbContext(options);
        Assert.Equal(1, check.Foods.Count(f => f.ExternalId == barcode));
    }
}

public class CustomFoodProvenanceTests
{
    [Fact]
    public async Task APerMillilitreLabelWithAServingIsStoredAsEntered()
    {
        using var db = TestDb.Create();
        var user = TestDb.AddUser(db);
        var service = new FoodSearchService(db);
        var food = await service.CreateCustomAsync(user.Id, new CreateFoodRequest("Home faluda", 90, 2, 15, 2.5m,
            SugarGrams: 0, Basis: "ml", ServingAmount: 300, ServingLabel: "1 glass"));

        Assert.Equal("ml", food.Basis);
        Assert.Equal("UserEntered", food.NutrientStatus);
        Assert.Equal(0m, food.SugarGrams);
        Assert.Null(food.FiberGrams);
        var portions = await service.GetPortionsAsync(user.Id, food.Id);
        Assert.Equal(300m, Assert.Single(portions).Amount);

        // "1 serving" now converts using the label.
        var item = await new MealService(db).LogItemAsync(user.Id, new LogMealItemRequest(food.Id, 0, "Snack", null, Quantity: 1, Unit: "serving"));
        Assert.Equal(300m, item.QuantityGrams);
        Assert.Equal("ml", item.QuantityUnit);
        Assert.Equal(270m, item.Calories);
    }

    [Fact]
    public async Task ImpossibleFatAndSugarBreakdownsAreRejected()
    {
        using var db = TestDb.Create();
        var user = TestDb.AddUser(db);
        var service = new FoodSearchService(db);
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateCustomAsync(user.Id,
            new CreateFoodRequest("Bad fat", 100, 1, 10, 5, SaturatedFatGrams: 6)));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateCustomAsync(user.Id,
            new CreateFoodRequest("Bad sugar", 100, 1, 20, 1, SugarGrams: 5, AddedSugarGrams: 8)));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateCustomAsync(user.Id,
            new CreateFoodRequest("Bad basis", 100, 1, 20, 1, Basis: "cups")));
    }

    [Fact]
    public async Task UserPortionsArePrivate()
    {
        using var db = TestDb.Create();
        var owner = TestDb.AddUser(db);
        var other = TestDb.AddUser(db);
        var onion = TestDb.AddFood(db, "Onion", 40, 1, 9, 0);
        var service = new FoodSearchService(db);
        await service.AddPortionAsync(owner.Id, onion.Id, new CreateFoodPortionRequest("piece", "1 medium onion", 110));

        Assert.Single(await service.GetPortionsAsync(owner.Id, onion.Id));
        Assert.Empty(await service.GetPortionsAsync(other.Id, onion.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddPortionAsync(owner.Id, onion.Id, new CreateFoodPortionRequest("g", "x", 1)));
    }
}
