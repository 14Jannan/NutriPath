using System.Net;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using NutriPath.Api.Services;

namespace NutriPath.Api.Tests;

public class PackagedFoodLookupTests
{
    [Theory]
    [InlineData("4006381333931", true)]
    [InlineData("036000291452", true)]
    [InlineData("96385074", true)]
    [InlineData("04006381333931", true)]
    [InlineData("4006381333932", false)]
    [InlineData("00000000", false)]
    [InlineData("../product", false)]
    public void BarcodeRequiresAValidGtin(string barcode, bool expected) =>
        Assert.Equal(expected, PackagedFoodLookup.IsValidBarcode(barcode));

    [Fact]
    public async Task ProviderPreservesReportedZeroAndUnavailableNutrients()
    {
        using var client = CreateClient(HttpStatusCode.OK, """
            {
              "status": 1,
              "product": {
                "product_name": "Example cereal",
                "brands": "Example",
                "traces": "en:milk",
                "nutriments": {"energy-kcal_100g": 350, "sugars_100g": 0, "sodium_100g": "0.15"}
              }
            }
            """);
        var product = await new OpenFoodFactsProvider(client).FindAsync("4006381333931", default);

        Assert.NotNull(product);
        Assert.Equal("Open Food Facts", product.SourceName);
        Assert.Equal("en:milk", product.MayContain);
        Assert.Equal(350m, product.NutrientsPer100["energy-kcal"]);
        Assert.Equal(0m, product.NutrientsPer100["sugars"]);
        Assert.Equal(0.15m, product.NutrientsPer100["sodium"]);
        Assert.Null(product.NutrientsPer100["added-sugars"]);
        Assert.Null(product.Allergens);
    }

    [Fact]
    public async Task ProviderDistinguishesMissingProductFromUnavailableService()
    {
        using var missing = CreateClient(HttpStatusCode.NotFound, "");
        using var unavailable = CreateClient(HttpStatusCode.ServiceUnavailable, "");
        Assert.Null(await new OpenFoodFactsProvider(missing).FindAsync("4006381333931", default));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            new OpenFoodFactsProvider(unavailable).FindAsync("4006381333931", default));
    }

    [Fact]
    public async Task CacheServesKnownMissWhenProviderBudgetIsExhausted()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var limiter = new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
        {
            PermitLimit = 1,
            SegmentsPerWindow = 1,
            Window = TimeSpan.FromMinutes(1)
        });
        using var client = CreateClient(HttpStatusCode.NotFound, "");
        var lookup = new PackagedFoodLookup(new OpenFoodFactsProvider(client), cache, limiter);

        Assert.Equal((null, false), await lookup.FindAsync("4006381333931", default));
        Assert.Equal((null, false), await lookup.FindAsync("4006381333931", default));
        Assert.Equal((null, true), await lookup.FindAsync("036000291452", default));
    }

    private static HttpClient CreateClient(HttpStatusCode status, string body) =>
        new(new StubHandler(status, body)) { BaseAddress = new Uri("https://world.openfoodfacts.org/") };

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }
}
