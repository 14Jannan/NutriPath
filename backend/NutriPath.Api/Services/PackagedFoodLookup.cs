using System.Net;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Caching.Memory;

namespace NutriPath.Api.Services;

public sealed record PackagedProduct(
    string Barcode, string? Name, string? Brand, string? ImageUrl, string? ServingSize,
    string? Ingredients, string? Allergens, string? MayContain, DateTimeOffset? UpdatedAt,
    IReadOnlyDictionary<string, decimal?> NutrientsPer100,
    string MeasurementBasis, string SourceName, string SourceUrl);

public interface IPackagedFoodProvider
{
    Task<PackagedProduct?> FindAsync(string barcode, CancellationToken cancellationToken);
}

public sealed class OpenFoodFactsProvider(HttpClient client) : IPackagedFoodProvider
{
    private static readonly string[] NutrientKeys =
    [
        "energy-kcal", "energy-kj", "proteins", "carbohydrates", "fat", "saturated-fat",
        "trans-fat", "sugars", "added-sugars", "fiber", "sodium", "salt",
        "vitamin-a", "vitamin-b1", "vitamin-b2", "vitamin-b6", "vitamin-b9", "vitamin-b12",
        "vitamin-c", "vitamin-d", "vitamin-e", "vitamin-k", "calcium", "iron",
        "magnesium", "potassium", "phosphorus", "zinc", "iodine"
    ];

    public async Task<PackagedProduct?> FindAsync(string barcode, CancellationToken cancellationToken)
    {
        const string fields = "product_name,brands,image_front_url,serving_size,ingredients_text,allergens,traces,last_modified_t,nutriments,nutrition_data_per";
        using var response = await client.GetAsync($"api/v2/product/{barcode}.json?fields={fields}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        if (Number(root, "status") == 0)
            return null;
        if (Number(root, "status") != 1 || !root.TryGetProperty("product", out var product)
            || product.ValueKind != JsonValueKind.Object)
            throw new JsonException("Invalid Open Food Facts response.");

        product.TryGetProperty("nutriments", out var nutriments);
        var nutrients = NutrientKeys.ToDictionary(key => key, key => Number(nutriments, $"{key}_100g"));
        var modified = Number(product, "last_modified_t");
        var image = Text(product, "image_front_url");
        if (!Uri.TryCreate(image, UriKind.Absolute, out var imageUri)
            || imageUri.Scheme != "https" || imageUri.Host != "images.openfoodfacts.org")
            image = null;

        return new(barcode, Text(product, "product_name"), Text(product, "brands"), image,
            Text(product, "serving_size"), Text(product, "ingredients_text"), Text(product, "allergens"),
            Text(product, "traces"),
            modified is >= 0 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds((long)modified.Value) : null,
            nutrients, "Open Food Facts normalized 100 g or 100 mL basis", "Open Food Facts",
            $"https://world.openfoodfacts.org/product/{barcode}");
    }

    private static decimal? Number(JsonElement item, string key)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(key, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) && number >= 0)
            return number;
        if (value.ValueKind == JsonValueKind.String && decimal.TryParse(value.GetString(),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out number) && number >= 0)
            return number;
        return null;
    }

    private static string? Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
}

public sealed class PackagedFoodLookup(IPackagedFoodProvider provider, IMemoryCache cache,
    SlidingWindowRateLimiter limiter)
{
    public static bool IsValidBarcode(string value)
    {
        if (value.Length is not (8 or 12 or 13 or 14))
            return false;

        var sum = 0;
        for (var offset = 0; offset < value.Length; offset++)
        {
            var digit = value[^(offset + 1)];
            if (!char.IsAsciiDigit(digit))
                return false;
            sum += (digit - '0') * (offset % 2 == 0 ? 1 : 3);
        }

        return sum > 0 && sum % 10 == 0;
    }

    public async Task<(PackagedProduct? Product, bool RateLimited)> FindAsync(
        string barcode, CancellationToken cancellationToken)
    {
        var key = $"packaged-product:{barcode}";
        if (cache.TryGetValue<PackagedProduct>(key, out var cached))
            return (cached, false);

        using var lease = limiter.AttemptAcquire();
        if (!lease.IsAcquired)
            return (null, true);

        var product = await provider.FindAsync(barcode, cancellationToken);
        cache.Set(key, product, product is null ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(12));
        return (product, false);
    }
}
