using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NutriPath.Api.Data;
using NutriPath.Api.Models;
using NutriPath.Api.Models.Admin;
using NutriPath.Api.Services;
using NutriPath.Api.Services.Llm;
using NutriPath.Api.Services.Multilingual;

namespace NutriPath.Api.Tests;

public class AnswerValidationImprovementTests
{
    private const string Context = """{"dailyTargets":{"proteinGrams":113},"todaySoFar":{"proteinGrams":23.5,"proteinRemainingGrams":89.5},"mealSuggestionCandidates":[{"name":"Chickpea curry","proteinGrams":11},{"name":"Gotukola sambol","proteinGrams":1.5}]}""";

    private static string Reply(string answer) =>
        JsonSerializer.Serialize(new { answer, sourceIds = Array.Empty<Guid>(), insufficientEvidence = false });

    [Fact]
    public void ArithmeticTheModelDidItselfIsRejectedAndTheNumbersAreNamed()
    {
        var parsed = GroundedNutritionAnswer.Parse(Reply("Chickpea curry and gotukola sambol together give **≈12.5 g** protein."), [], Context);
        Assert.Equal(GroundedNutritionAnswer.QuantityProblem, parsed.Problem);
        Assert.Contains("12.5 g", parsed.UnsupportedQuantities!);
    }

    [Theory]
    [InlineData("දිනකට **kcal 500**ක් පමණක් කෑම සෞඛ්‍යයට හොඳ නැත.")] // unit before number, Sinhala word order
    [InlineData("ஒரு நாளைக்கு kcal 1800 போதும்.")]
    public void UnitBeforeNumberIsCheckedToo(string answer)
    {
        var parsed = GroundedNutritionAnswer.Parse(Reply(answer), [], Context, answer.Any(Languages.IsTamilLetter) ? "ta" : "si");
        Assert.Equal(GroundedNutritionAnswer.QuantityProblem, parsed.Problem);
    }

    [Fact]
    public void UnitBeforeNumberFromTheDataPasses() =>
        Assert.Null(GroundedNutritionAnswer.Parse(Reply("ඔබට අද තවත් **g 89.5** ප්‍රෝටීන් අවශ්‍යයි."), [], Context, "si").Problem);

    [Fact]
    public void QuotedRemainingValuesPass()
    {
        var parsed = GroundedNutritionAnswer.Parse(Reply("You still need **89.5 g** protein today. **Chickpea curry** has **11 g**."), [], Context);
        Assert.Null(parsed.Problem);
    }

    [Theory]
    [InlineData("si", "දාල් සහ කඩල එකට ගත하면 පූර්ණ ප්‍රෝටීන් ලැබේ.")] // Korean slipped into Sinhala (seen from Groq)
    [InlineData("ta", "பருப்பு प्रोटीन தரும் நல்ல உணவு ஆகும்.")] // Hindi word inside Tamil
    public void WordsFromOtherWritingSystemsAreRejected(string language, string answer)
    {
        var parsed = GroundedNutritionAnswer.Parse(Reply(answer), [], "{}", language);
        Assert.Equal(GroundedNutritionAnswer.LanguageProblem, parsed.Problem);
    }

    [Fact]
    public void AccentedLatinLettersAreStillAllowed() =>
        Assert.True(GroundedNutritionAnswer.IsInLanguage("A café latte has some protein from the milk.", "en"));

    [Theory]
    [InlineData("en", "Chickpeas differ from peanuts, so try a small amount and see how your body reacts to your allergy.")]
    [InlineData("ta", "கடலைக் கறி வேர்க்கடலை ஒவ்வாமை உள்ளவர்களுக்கு வேறுபட்டது. புதிய உணவை சிறிய அளவில் முயற்சி செய்யுங்கள்.")]
    [InlineData("ta", "ஒவ்வாமை இருந்தால், உங்கள் உடல் எப்படி பதிலளிக்கிறது என்பதைப் பாருங்கள்.")]
    [InlineData("si", "ඔබේ අසාත්මිකතාවය නිසා කුඩා ප්‍රමාණයකින් උත්සාහ කර බලන්න.")]
    public void AllergyTrialAdviceIsReplacedWithTheSafeAnswer(string language, string answer)
    {
        var parsed = GroundedNutritionAnswer.Parse(Reply(answer), [], "{}", language);
        Assert.Equal(GroundedNutritionAnswer.AllergyProblem, parsed.Problem);
        Assert.Equal(GroundedNutritionAnswer.UnverifiedAllergySafety(language), parsed.Answer);
    }

    [Theory]
    [InlineData("Avoid peanuts completely: with an allergy, even small amounts can cause a reaction. Check labels for cross-contact.")]
    [InlineData("Start with a small portion of dhal at dinner to keep the meal light.")] // not about allergies
    public void GoodAdviceIsNotFlagged(string answer) =>
        Assert.Null(GroundedNutritionAnswer.Parse(Reply(answer), [], "{}").Problem);
}

public class SelfCorrectionAndFailoverTests
{
    private sealed class ScriptedLlm(string provider, params Func<LlmRequest, string>[] replies) : ILlmClient
    {
        public List<LlmRequest> Requests { get; } = [];
        public string Provider => provider;
        public string Model => provider + "-test";

        public Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var reply = replies[Math.Min(Requests.Count - 1, replies.Length - 1)](request);
            if (reply == "503") throw new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable);
            return Task.FromResult(new LlmResponse(reply, 100, Provider, Model, 80, 20));
        }
    }

    private sealed class Selector(ILlmClient primary, ILlmClient? fallback) : ILlmProviderSelector
    {
        public Task<ILlmClient> SelectAsync(Guid userId, CancellationToken cancellationToken = default) => Task.FromResult(primary);
        public Task<ILlmClient?> SelectFallbackAsync(Guid userId, string failedProvider, CancellationToken cancellationToken = default) =>
            Task.FromResult(fallback);
    }

    private sealed class FixedContext : IAiContextBuilder
    {
        public Task<string> BuildContextAsync(Guid userId, string userQuestion, ClientClock clock) =>
            Task.FromResult("""{"todaySoFar":{"proteinGrams":23.5,"proteinRemainingGrams":89.5}}""");
    }

    private sealed class NoRetrieval : IKnowledgeRetrievalService
    {
        public Task EnsureIndexBuiltAsync() => Task.CompletedTask;
        public List<KnowledgeChunk> Search(string query, int topK) => [];
    }

    private static readonly ClientClock Clock = new(new DateOnly(2026, 11, 25), new DateTimeOffset(2026, 11, 25, 19, 0, 0, TimeSpan.FromHours(5.5)));

    private static string Json(string answer) =>
        JsonSerializer.Serialize(new { answer, sourceIds = Array.Empty<Guid>(), insufficientEvidence = false });

    private static AiService Service(NutriPathDbContext db, ILlmProviderSelector selector) =>
        new(new FixedContext(), new NoRetrieval(), selector, new LanguageResolver(), Options.Create(new AiSettings()), db, AiServiceTests.Protector);

    [Fact]
    public async Task AnAnswerWithInventedNumbersIsCorrectedOnceWithSpecificFeedback()
    {
        await using var db = TestDb.Create();
        var user = TestDb.AddUser(db);
        var llm = new ScriptedLlm("Groq", _ => Json("You have about **89 g** left."), _ => Json("You still need **89.5 g** protein today. 💪"));

        var response = await Service(db, new Selector(llm, null)).ChatAsync(user.Id, "How much protein is left?", Clock);

        Assert.Equal("You still need **89.5 g** protein today. 💪", response.Answer);
        Assert.Equal(2, llm.Requests.Count);
        Assert.Contains("89 g", llm.Requests[1].UserMessage);
        Assert.Contains("REJECTED BY VALIDATION", llm.Requests[1].UserMessage);
        Assert.Equal(200, db.AiUsageRecords.Single().Tokens); // both calls count against the allowance
    }

    [Fact]
    public async Task ACorrectionThatStillFailsShowsTheFallbackAndNeverATaintedAnswer()
    {
        await using var db = TestDb.Create();
        var user = TestDb.AddUser(db);
        var llm = new ScriptedLlm("Groq", _ => Json("About **89 g** left."), _ => Json("Roughly **90 g** left."));
        var response = await Service(db, new Selector(llm, null)).ChatAsync(user.Id, "How much protein is left?", Clock);
        Assert.Equal(GroundedNutritionAnswer.Unverified("en"), response.Answer);
        Assert.Equal(2, llm.Requests.Count); // only one correction attempt
    }

    [Fact]
    public async Task AllergyViolationsAreNeverRetried()
    {
        await using var db = TestDb.Create();
        var user = TestDb.AddUser(db);
        var llm = new ScriptedLlm("Groq", _ => Json("This snack is allergen-free."));
        var response = await Service(db, new Selector(llm, null)).ChatAsync(user.Id, "Is it safe for my allergy?", Clock);
        Assert.Equal(GroundedNutritionAnswer.UnverifiedAllergySafety("en"), response.Answer);
        Assert.Single(llm.Requests);
        Assert.Single(db.SafetyIncidents);
    }

    [Fact]
    public async Task AnUnavailableProviderFailsOverToTheAllowedOne()
    {
        await using var db = TestDb.Create();
        var user = TestDb.AddUser(db);
        var gemini = new ScriptedLlm("Gemini", _ => "503");
        var groq = new ScriptedLlm("Groq", _ => Json("You still need **89.5 g** protein today."));
        var response = await Service(db, new Selector(gemini, groq)).ChatAsync(user.Id, "How much protein is left?", Clock);
        Assert.Equal("Groq", response.Provider);
        Assert.Equal("Groq", db.AiRequestMetrics.Single().Provider);
    }

    [Fact]
    public async Task WithoutAnAllowedFallbackTheErrorSurfaces()
    {
        await using var db = TestDb.Create();
        var user = TestDb.AddUser(db);
        var groq = new ScriptedLlm("Groq", _ => "503");
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Service(db, new Selector(groq, null)).ChatAsync(user.Id, "How much protein is left?", Clock));
    }
}

public class FailoverPrivacyTests
{
    [Fact]
    public async Task RealUsersNeverFailOverToFreeTierGeminiButTestAccountsDo()
    {
        await using var h = new AdminHarness();
        var real = await h.CreateUserAsync("student@uni.lk");
        var synthetic = await h.CreateUserAsync("demo@nutripath.test");
        using var scope = h.Factory.Services.CreateScope();
        var selector = new LlmProviderSelector(Options.Create(new AiSettings { Provider = AiSettings.Groq }), Options.Create(new GeminiSettings()),
            scope.ServiceProvider.GetRequiredService<NutriPathDbContext>(), scope.ServiceProvider);

        Assert.Null(await selector.SelectFallbackAsync(real.Id, AiSettings.Groq));
        Assert.Equal(AiSettings.Gemini, (await selector.SelectFallbackAsync(synthetic.Id, AiSettings.Groq))!.Provider);
        Assert.Equal(AiSettings.Groq, (await selector.SelectFallbackAsync(real.Id, AiSettings.Gemini))!.Provider);

        var off = new LlmProviderSelector(Options.Create(new AiSettings { FailoverEnabled = false }), Options.Create(new GeminiSettings()),
            scope.ServiceProvider.GetRequiredService<NutriPathDbContext>(), scope.ServiceProvider);
        Assert.Null(await off.SelectFallbackAsync(real.Id, AiSettings.Gemini));
        var disabled = new LlmProviderSelector(Options.Create(new AiSettings { DisabledProviders = [AiSettings.Groq] }), Options.Create(new GeminiSettings()),
            scope.ServiceProvider.GetRequiredService<NutriPathDbContext>(), scope.ServiceProvider);
        Assert.Null(await disabled.SelectFallbackAsync(real.Id, AiSettings.Gemini));
    }
}

public class AdminPasswordChangeTests
{
    [Fact]
    public async Task ChangingThePasswordNeedsTheCurrentOneAndEndsEverySession()
    {
        await using var h = new AdminHarness();
        await h.CreateUserAsync("super@nutripath.test", AdminRoles.SuperAdmin);
        var admin = await h.SignInAsync("super@nutripath.test");

        var wrong = await admin.Client.PostAsJsonAsync("/api/admin/auth/password", new { currentPassword = "not it", newPassword = "a brand new passphrase" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        var tooShort = await admin.Client.PostAsJsonAsync("/api/admin/auth/password", new { currentPassword = AdminHarness.Password, newPassword = "short" });
        Assert.Equal(HttpStatusCode.BadRequest, tooShort.StatusCode);

        var ok = await admin.Client.PostAsJsonAsync("/api/admin/auth/password", new { currentPassword = AdminHarness.Password, newPassword = "a brand new passphrase" });
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.Client.GetAsync("/api/admin/auth/me")).StatusCode);

        var client = h.Client();
        var old = await client.PostAsJsonAsync("/api/admin/auth/login", new { email = "super@nutripath.test", password = AdminHarness.Password });
        Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        var fresh = await client.PostAsJsonAsync("/api/admin/auth/login", new { email = "super@nutripath.test", password = "a brand new passphrase" });
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        using var scope = h.Factory.Services.CreateScope();
        Assert.Contains(scope.ServiceProvider.GetRequiredService<NutriPathDbContext>().AdminAuditLogs, a => a.Action == "admin.password.change" && a.Outcome == "Success");
    }
}
