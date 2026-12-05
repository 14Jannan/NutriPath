using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NutriPath.Api.Controllers;
using NutriPath.Api.DTOs;
using NutriPath.Api.Services;
using NutriPath.Api.Services.Ocr;

namespace NutriPath.Api.Tests;

public class NutritionLabelParserTests
{
    // Synthetic labels in the common layouts.
    private const string TwoColumn = """
        NUTRITION INFORMATION
        Typical values   Per 100g   Per 30g serving
        Energy   1580 kJ / 378 kcal   474 kJ / 113 kcal
        Fat   12.0 g   3.6 g
        of which saturates   5.1 g   1.5 g
        Carbohydrate   58 g   17.4 g
        of which sugars   21 g   6.3 g
        Fibre   4.5 g   1.4 g
        Protein   8.2 g   2.5 g
        Salt   0.75 g   0.23 g
        """;

    [Fact]
    public void ThePer100ColumnIsReadFromATwoColumnLabel()
    {
        var r = NutritionLabelParser.Parse(TwoColumn);
        Assert.Equal("g", r.Basis);
        Assert.True(r.BasisFound);
        Assert.Equal(378m, r.Calories);
        Assert.Equal(12.0m, r.FatGrams);
        Assert.Equal(5.1m, r.SaturatedFatGrams);
        Assert.Equal(58m, r.CarbsGrams);
        Assert.Equal(21m, r.SugarGrams);
        Assert.Equal(4.5m, r.FiberGrams);
        Assert.Equal(8.2m, r.ProteinGrams);
        Assert.Equal(300m, r.SodiumMilligrams); // 0.75 g salt × 400
        Assert.Contains(r.Derived, d => d.Contains("salt"));
        Assert.True(r.HasCoreValues);
        Assert.Empty(r.Missing);
        Assert.Null(r.TransFatGrams); // not on the label: unknown, not zero
    }

    [Fact]
    public void ThePer100ColumnIsFoundWhenItComesSecond()
    {
        var r = NutritionLabelParser.Parse("""
            Nutrition   Per serving (25g)   Per 100g
            Energy   100 kcal   400 kcal
            Protein   2 g   8 g
            Carbohydrate   15 g   60 g
            Fat   3 g   12 g
            """);
        Assert.Equal(400m, r.Calories);
        Assert.Equal(8m, r.ProteinGrams);
        Assert.Equal(12m, r.FatGrams);
    }

    [Fact]
    public void APerServingLabelIsScaledByItsServingSizeAndSaysSo()
    {
        var r = NutritionLabelParser.Parse("""
            Nutrition Facts
            Serving size 2 biscuits (25 g)
            Amount per serving
            Calories 120
            Calories from Fat 45
            Total Fat 5g 6%
            Saturated Fat 2g 10%
            Trans Fat 0g
            Sodium 90mg 4%
            Total Carbohydrate 17g 6%
            Dietary Fiber 1g 4%
            Total Sugars 7g
            Includes 5g Added Sugars 10%
            Protein 2g
            """);
        Assert.Equal("g", r.Basis);
        Assert.False(r.BasisFound);
        Assert.Equal(25m, r.ServingAmount);
        Assert.Equal(480m, r.Calories);
        Assert.Equal(20m, r.FatGrams); // not 45 from "Calories from Fat"
        Assert.Equal(8m, r.SaturatedFatGrams);
        Assert.Equal(0m, r.TransFatGrams); // stated as 0, so known to be 0
        Assert.Equal(360m, r.SodiumMilligrams);
        Assert.Equal(68m, r.CarbsGrams);
        Assert.Equal(28m, r.SugarGrams);
        Assert.Equal(20m, r.AddedSugarGrams);
        Assert.Equal(8m, r.ProteinGrams);
        Assert.Contains(r.Derived, d => d.Contains("scaled to per 100"));
    }

    [Fact]
    public void KilojoulesOnlyAreConvertedAndMarked()
    {
        var r = NutritionLabelParser.Parse("Per 100 ml\nEnergy (kJ) 180\nProtein 3.4 g\nCarbohydrate 4.8 g\nFat 1.5 g");
        Assert.Equal("ml", r.Basis);
        Assert.Equal(Math.Round(180m / 4.184m, 1), r.Calories);
        Assert.Contains(r.Derived, d => d.Contains("kilojoules"));
    }

    [Fact]
    public void LessThanValuesAndImpossibleValuesAreLeftBlank()
    {
        var r = NutritionLabelParser.Parse("Per 100g\nEnergy 50 kcal\nProtein <0.5 g\nCarbohydrate 120 g\nFat 0.2 g");
        Assert.Null(r.ProteinGrams);
        Assert.Null(r.CarbsGrams);
        Assert.Contains(r.Warnings, w => w.Contains("less than"));
        Assert.Contains(r.Warnings, w => w.Contains("impossible"));
        Assert.False(r.HasCoreValues);
        Assert.Contains("Protein", r.Missing);
    }

    [Fact]
    public void CaloriesThatDontMatchTheMacrosAreFlagged()
    {
        // 879 looks like a misread 379.
        var r = NutritionLabelParser.Parse("Per 100g\nEnergy 879 kcal\nProtein 8 g\nCarbohydrate 60 g\nFat 12 g");
        Assert.Contains(r.Warnings, w => w.Contains("misread"));
    }

    [Fact]
    public void ALabelWithNoBasisSaysTheAmountIsUnknown()
    {
        var r = NutritionLabelParser.Parse("Energy 200 kcal\nProtein 5 g\nCarbohydrate 30 g\nFat 6 g");
        Assert.Null(r.Basis);
        Assert.Contains(r.Warnings, w => w.Contains("unknown"));
    }

    [Fact]
    public void SodiumInGramsBecomesMilligrams() =>
        Assert.Equal(400m, NutritionLabelParser.Parse("Per 100g\nSodium 0.4 g").SodiumMilligrams);

    [Fact]
    public void ImagesAreRecognisedByTheirBytes()
    {
        Assert.Equal("image/jpeg", NutritionLabelsController.SniffImageType([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Equal("image/png", NutritionLabelsController.SniffImageType([0x89, 0x50, 0x4E, 0x47, 0x0D]));
        Assert.Null(NutritionLabelsController.SniffImageType("GIF89a"u8.ToArray()));
    }
}

public class NutritionLabelEndpointTests
{
    private const string Password = "test-only-password";

    private sealed class FakeOcr(string text) : IOcrProvider
    {
        public int Calls { get; private set; }
        public string Name => "fake";
        public bool IsConfigured => true;

        public Task<string> ReadTextAsync(byte[] image, string contentType, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(text);
        }
    }

    private static async Task<HttpClient> SignedInAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory)
    {
        string email;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Data.NutriPathDbContext>();
            var user = TestDb.AddUser(db);
            user.PasswordHash = scope.ServiceProvider.GetRequiredService<IPasswordHasher>().Hash(Password);
            db.SaveChanges();
            email = user.Email;
        }
        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
        login.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.Content.ReadFromJsonAsync<AuthResponse>())!.AccessToken);
        return client;
    }

    private static MultipartFormDataContent Photo(byte[] bytes)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "image", "label.jpg");
        return form;
    }

    [Fact]
    public async Task WithoutAProviderPhotosAreRefusedButPastedTextWorks()
    {
        await using var factory = new NutriPathApiFactory();
        using var client = await SignedInAsync(factory);

        var status = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/foods/label/status");
        Assert.False(status.GetProperty("imageScanAvailable").GetBoolean());
        var scan = await client.PostAsync("/api/foods/label/scan", Photo([0xFF, 0xD8, 0xFF, 0xE0, 1, 2]));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, scan.StatusCode);

        var parsed = await client.PostAsJsonAsync("/api/foods/label/parse", new { text = "Per 100g\nEnergy 378 kcal\nProtein 8 g\nCarbohydrate 58 g\nFat 12 g" });
        parsed.EnsureSuccessStatusCode();
        var body = await parsed.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal(378m, body.GetProperty("reading").GetProperty("calories").GetDecimal());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/foods/label/parse", new { text = " " })).StatusCode);
    }

    [Fact]
    public async Task AConfiguredProviderReadsJpegsOnly()
    {
        var ocr = new FakeOcr("Per 100g\nEnergy 378 kcal\nProtein 8 g\nCarbohydrate 58 g\nFat 12 g");
        await using var factory = new NutriPathApiFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("Ocr:Provider", "fake");
            b.ConfigureTestServices(s => s.AddSingleton<IOcrProvider>(ocr));
        });
        using var client = await SignedInAsync(factory);

        var ok = await client.PostAsync("/api/foods/label/scan", Photo([0xFF, 0xD8, 0xFF, 0xE0, 1, 2]));
        ok.EnsureSuccessStatusCode();
        var body = await ok.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("fake", body.GetProperty("ocrProvider").GetString());
        Assert.Equal(8m, body.GetProperty("reading").GetProperty("proteinGrams").GetDecimal());

        var notAnImage = await client.PostAsync("/api/foods/label/scan", Photo("<svg onload=alert(1)>"u8.ToArray()));
        Assert.Equal(HttpStatusCode.BadRequest, notAnImage.StatusCode);
        Assert.Equal(1, ocr.Calls); // the fake image never reached the provider
    }
}
