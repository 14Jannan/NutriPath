using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NutriPath.Api.Data;
using NutriPath.Api.Models;
using NutriPath.Api.Services;

namespace NutriPath.Api.Tests;

public class PackagedFoodImportTests
{
    private const string Biscuits = "4006381333931";
    private const string NoNutrition = "036000291452";
    private const string Unknown = "96385074";

    private sealed class FakeProvider : IPackagedFoodProvider
    {
        public Task<PackagedProduct?> FindAsync(string barcode, CancellationToken cancellationToken) => Task.FromResult(barcode switch
        {
            Biscuits => new PackagedProduct(Biscuits, "Cream crackers", "Maliban", "https://images.openfoodfacts.org/x.jpg", "25 g",
                "Wheat flour, palm oil, salt, sugar, yeast", "en:gluten", "en:milk,en:peanuts", DateTimeOffset.UtcNow,
                new Dictionary<string, decimal?> { ["energy-kcal"] = 440, ["proteins"] = 9, ["carbohydrates"] = 70, ["fat"] = 14, ["sugars"] = 4, ["fiber"] = 3, ["salt"] = 1.2m },
                "Open Food Facts normalized 100 g or 100 mL basis", "Open Food Facts", $"https://world.openfoodfacts.org/product/{Biscuits}"),
            NoNutrition => new PackagedProduct(NoNutrition, "Mystery drink", null, null, null, null, null, null, null,
                new Dictionary<string, decimal?> { ["energy-kcal"] = null }, "basis", "Open Food Facts", "https://world.openfoodfacts.org/"),
            _ => null,
        });
    }

    private sealed class Factory : NutriPathApiFactory
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.ConfigureTestServices(builder, services =>
                services.AddSingleton<IPackagedFoodProvider>(new FakeProvider()));
        }
    }

    private static async Task<(Factory Factory, HttpClient Client, Guid UserId)> CreateAsync(params string[] allergies)
    {
        var factory = new Factory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<NutriPathDbContext>();
        var user = new User { Email = $"{Guid.NewGuid():N}@uni.lk", EmailVerified = true, PasswordHash = "x" };
        user.Profile = new UserProfile { UserId = user.Id, FullName = "Student", Allergies = [.. allergies] };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            scope.ServiceProvider.GetRequiredService<IJwtTokenService>().CreateAccessToken(user).token);
        return (factory, client, user.Id);
    }

    [Fact]
    public async Task AScannedProductBecomesAnAttributedCatalogueFoodWithAllergyWarnings()
    {
        var (factory, client, _) = await CreateAsync("Peanuts", "Gluten");
        await using var _ = factory;

        var response = await client.PostAsync($"/api/foods/barcode/{Biscuits}/import", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var food = body.GetProperty("food");
        Assert.Equal("Cream crackers (Maliban)", food.GetProperty("name").GetString());
        Assert.Equal(100m, food.GetProperty("servingSizeGrams").GetDecimal());
        Assert.Equal(480m, food.GetProperty("sodiumMilligrams").GetDecimal()); // 1.2 g salt × 400
        Assert.Equal("Open Food Facts", food.GetProperty("sourceName").GetString());
        var matches = body.GetProperty("allergyMatches").EnumerateArray().Select(m => (m.GetProperty("allergy").GetString(), m.GetProperty("level").GetString())).ToList();
        Assert.Contains(("Gluten", "contains"), matches);
        Assert.Contains(("Peanuts", "may contain"), matches);
        Assert.False(body.GetProperty("allergenInfoMissing").GetBoolean());

        // Scanning again reuses the same catalogue row, which search and logging can use.
        await client.PostAsync($"/api/foods/barcode/{Biscuits}/import", null);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<NutriPathDbContext>();
        var row = await db.Foods.Include(f => f.DataSource).SingleAsync(f => f.ExternalId == Biscuits);
        Assert.Null(row.CreatedByUserId);
        Assert.Equal("Gluten; may contain: Milk, Peanuts", row.Allergens);
        Assert.Contains("ODbL", row.DataSource!.License);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/foods/{row.Id}")).StatusCode);
    }

    [Fact]
    public async Task VerifiedRowsAreNotOverwritten()
    {
        var (factory, client, _) = await CreateAsync();
        await using var _ = factory;
        await client.PostAsync($"/api/foods/barcode/{Biscuits}/import", null);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NutriPathDbContext>();
            var row = await db.Foods.SingleAsync(f => f.ExternalId == Biscuits);
            row.IsVerified = true;
            row.Calories = 430;
            await db.SaveChangesAsync();
        }
        await client.PostAsync($"/api/foods/barcode/{Biscuits}/import", null);
        using var check = factory.Services.CreateScope();
        Assert.Equal(430m, (await check.ServiceProvider.GetRequiredService<NutriPathDbContext>().Foods.SingleAsync(f => f.ExternalId == Biscuits)).Calories);
    }

    [Fact]
    public async Task UnknownProductsAndMissingNutritionAreRefusedNotGuessed()
    {
        var (factory, client, _) = await CreateAsync();
        await using var _ = factory;
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/foods/barcode/{Unknown}/import", null)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsync($"/api/foods/barcode/{NoNutrition}/import", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/foods/barcode/12345/import", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().PostAsync($"/api/foods/barcode/{Biscuits}/import", null)).StatusCode);
    }

    [Theory]
    [InlineData("Peanuts", null, null, "Contains groundnut oil", "ingredient")]
    [InlineData("Dairy", "Whey Powder", null, null, "contains")]
    [InlineData("Milk", null, null, "Peanut butter, cream crackers", null)] // not dairy words
    [InlineData("Tree nuts", null, null, "Roasted peanuts", null)]
    [InlineData("Sesame", null, "Sesame", null, "may contain")]
    public void AllergensAreMatchedBySynonymsWithoutFalseAlarms(string allergy, string? allergens, string? mayContain, string? ingredients, string? expected)
    {
        var match = AllergenMatcher.Match([allergy], allergens, mayContain, ingredients).SingleOrDefault();
        Assert.Equal(expected, match?.Level);
    }

    [Theory]
    [InlineData("en:milk,en:soybeans", "Milk, Soybeans")]
    [InlineData("en:sulphur-dioxide-and-sulphites", "Sulphur Dioxide And Sulphites")]
    [InlineData("", null)]
    public void AllergenTagsBecomeReadable(string tags, string? expected) => Assert.Equal(expected, PackagedFoodImporter.Readable(tags));
}
