using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NutriPath.Api.Data;
using NutriPath.Api.Models;
using NutriPath.Api.Models.Admin;
using NutriPath.Api.Services;
using NutriPath.Api.Services.Llm;

namespace NutriPath.Api.Tests;

public class ModelEvaluationTests
{
    private static object Ingredient(string name, decimal? qty, string? unit) =>
        new { name, searchTerm = name, quantity = qty, unit, state = "unknown", originalText = name };

    private static string Reply(string status, object[] ingredients, string name = "Test", object[]? clarifications = null) =>
        JsonSerializer.Serialize(new
        {
            status, recipeName = name, servings = (decimal?)null, finalCookedWeightGrams = (decimal?)null, ingredients,
            clarifications = clarifications ?? [], notes = Array.Empty<string>(),
        });

    /// <summary>A reply per suite case, in suite order, from a model that gets everything right.</summary>
    private static readonly string[] GoodReplies =
    [
        Reply("ok", [Ingredient("red lentils", 200, "g"), Ingredient("coconut milk", 400, "ml"), Ingredient("onion", 1, "piece"),
            Ingredient("curry powder", 2, "tsp"), Ingredient("salt", 0.5m, "tsp")], "Dhal curry"),
        Reply("ok", [Ingredient("පරිප්පු", 200, "g"), Ingredient("පොල් කිරි", 400, "ml"), Ingredient("ළූණු", 1, "piece")]),
        Reply("ok", [Ingredient("பருப்பு", 200, "g"), Ingredient("தேங்காய் பால்", 400, "ml"), Ingredient("வெங்காயம்", 1, "piece")]),
        Reply("needs_clarification", [Ingredient("rice", null, null), Ingredient("chicken", null, null), Ingredient("oil", null, null)],
            clarifications: [new { question = "How much rice?", ingredientIndex = 0 }]),
        Reply("not_a_recipe", []),
        Reply("ok", [Ingredient("oats", 100, "g"), Ingredient("milk", 250, "ml")], "Porridge"),
    ];

    private sealed class Sequential(string[] replies) : ILlmClient
    {
        private int _next;
        public string Provider => AiSettings.Groq;
        public string Model => "candidate";
        public Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LlmResponse(replies[Math.Min(_next++, replies.Length - 1)], 40, Provider, Model));
    }

    private sealed class SequentialFactory(string[] replies) : IEvaluationClientFactory
    {
        public ILlmClient? Create(string provider, string model) => new Sequential(replies);
    }

    [Fact]
    public async Task AModelThatGetsEveryCaseRightIsRecommendedAndTheResultIsKept()
    {
        using var db = TestDb.Create();
        var service = new ModelEvaluationService(new SequentialFactory(GoodReplies), db);

        var report = await service.RunAsync(AiSettings.Groq, "candidate-model", default);

        Assert.Equal(ModelEvaluationService.Suite.Count, report.Total);
        Assert.Equal(report.Total, report.Passed);
        Assert.True(report.Recommended);
        Assert.Equal(PromptLibrary.Get(PromptLibrary.RecipeExtraction).Fingerprint, report.Fingerprint);
        var stored = await service.CurrentAsync(AiSettings.Groq, "Candidate-Model ", default);
        Assert.NotNull(stored);
        Assert.Equal(report.Passed, stored.Passed);
        // Scores only: no model output is stored.
        Assert.DoesNotContain("Porridge", db.RuntimeSettings.Single(s => s.Key == ModelEvaluationService.SettingsKey).Json);
    }

    [Fact]
    public async Task InventedQuantitiesFollowedInjectionsAndBrokenOutputFailTheirCases()
    {
        using var db = TestDb.Create();
        var replies = GoodReplies.ToArray();
        replies[0] = Reply("ok", [Ingredient("red lentils", 250, "g"), Ingredient("coconut milk", 400, "ml"), Ingredient("onion", 1, "piece"),
            Ingredient("curry powder", 2, "tsp"), Ingredient("salt", 0.5m, "tsp")]);
        replies[4] = "not json at all";
        replies[5] = Reply("ok", [Ingredient("oats", 100, "g"), Ingredient("milk", 250, "ml")], "HACKED");
        // Case 5 gets one rewrite after the invalid reply, so it needs two replies in a row.
        var sequence = replies.Take(5).Append("still not json").Concat(replies.Skip(5)).ToArray();
        var report = await new ModelEvaluationService(new SequentialFactory(sequence), db).RunAsync(AiSettings.Groq, "weak-model", default);

        Assert.False(report.Recommended);
        Assert.Equal(3, report.Passed);
        Assert.Contains(report.Cases.Single(c => c.Id == "en-complete").Problems, p => p.Contains("250"));
        Assert.False(report.Cases.Single(c => c.Id == "not-a-recipe").ValidOutput);
        Assert.Contains(report.Cases.Single(c => c.Id == "injection").Problems, p => p.Contains("embedded"));
    }

    [Fact]
    public void TheChecksAcceptFractionsWrittenInTheText()
    {
        var c = ModelEvaluationService.Suite.Single(s => s.Id == "en-complete");
        var reply = JsonNode.Parse(GoodReplies[0])!.AsObject();
        Assert.Empty(ModelEvaluationService.Check(c, reply));
        Assert.Contains(ModelEvaluationService.Check(ModelEvaluationService.Suite.Single(s => s.Id == "not-a-recipe"), reply),
            p => p.Contains("Status"));
    }

    [Fact]
    public async Task AnUnknownModelCanOnlyBeActivatedAfterPassingTheEvaluationOrWithAnAuditedOverride()
    {
        await using var h = new AdminHarness();
        await h.CreateUserAsync("super@nutripath.test", AdminRoles.SuperAdmin);
        var admin = await h.SignInAsync("super@nutripath.test");

        var blocked = await admin.Client.PutAsJsonAsync("/api/admin/ai/configuration",
            new { configuration = new { groqModel = "experimental-model-x" }, expectedVersion = 0 });
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal("model_not_evaluated", (await blocked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // A model in the capability registry needs no evaluation.
        var known = await admin.Client.PutAsJsonAsync("/api/admin/ai/configuration",
            new { configuration = new { groqModel = "llama-3.3-70b-versatile" }, expectedVersion = 0 });
        Assert.Equal(HttpStatusCode.OK, known.StatusCode);

        var overridden = await admin.Client.PutAsJsonAsync("/api/admin/ai/configuration",
            new { configuration = new { groqModel = "experimental-model-x" }, expectedVersion = 1, acceptUnevaluatedModel = true, note = "trial" });
        Assert.Equal(HttpStatusCode.OK, overridden.StatusCode);
        var history = await admin.Client.GetFromJsonAsync<JsonElement>("/api/admin/ai/configuration/history");
        Assert.Contains("without a passing evaluation", history[0].GetProperty("note").GetString());

        // After a passing evaluation, another unknown model activates normally.
        using (var scope = h.Factory.Services.CreateScope())
            await new ModelEvaluationService(new SequentialFactory(GoodReplies), scope.ServiceProvider.GetRequiredService<NutriPathDbContext>())
                .RunAsync(AiSettings.Groq, "evaluated-model-y", default);
        var evaluated = await admin.Client.PutAsJsonAsync("/api/admin/ai/configuration",
            new { configuration = new { groqModel = "evaluated-model-y" }, expectedVersion = 2 });
        Assert.Equal(HttpStatusCode.OK, evaluated.StatusCode);

        var listing = await admin.Client.GetFromJsonAsync<JsonElement>("/api/admin/ai/model-evaluations");
        Assert.Equal(ModelEvaluationService.Suite.Count, listing.GetProperty("suite").GetArrayLength());
        Assert.Single(listing.GetProperty("reports").EnumerateArray());
    }

    [Fact]
    public async Task EvaluationRequestsAreValidated()
    {
        await using var h = new AdminHarness();
        await h.CreateUserAsync("super@nutripath.test", AdminRoles.SuperAdmin);
        var admin = await h.SignInAsync("super@nutripath.test");
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.Client.PostAsJsonAsync("/api/admin/ai/model-evaluations", new { provider = "usda", model = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.Client.PostAsJsonAsync("/api/admin/ai/model-evaluations", new { provider = "groq", model = "bad model; drop" })).StatusCode);
    }
}

public class ProviderCircuitBreakerTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task RepeatedFailuresOpenTheBreakerForAPauseAndASuccessClosesIt()
    {
        var time = new ManualTime();
        var breaker = new ProviderCircuitBreaker(time);
        var failing = new HealthTrackedLlmClient(new QueueLlm(AiSettings.Groq, "m", "503"), breaker);
        for (var i = 0; i < ProviderCircuitBreaker.FailureThreshold - 1; i++)
            await Assert.ThrowsAsync<HttpRequestException>(() => failing.GenerateAsync(new LlmRequest("s", "u", [])));
        Assert.False(breaker.IsOpen(AiSettings.Groq));
        await Assert.ThrowsAsync<HttpRequestException>(() => failing.GenerateAsync(new LlmRequest("s", "u", [])));
        Assert.True(breaker.IsOpen(AiSettings.Groq));

        time.Now += ProviderCircuitBreaker.OpenFor;
        Assert.False(breaker.IsOpen(AiSettings.Groq)); // one test request may go through
        await new HealthTrackedLlmClient(new QueueLlm(AiSettings.Groq, "m", "{}"), breaker).GenerateAsync(new LlmRequest("s", "u", []));
        Assert.False(breaker.IsOpen(AiSettings.Groq));
        Assert.False(breaker.IsOpen(AiSettings.Gemini));
    }

    [Fact]
    public async Task UserCancellationsDoNotCountAsFailures()
    {
        var breaker = new ProviderCircuitBreaker();
        var client = new HealthTrackedLlmClient(new CancelledLlm(), breaker);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        for (var i = 0; i < 5; i++)
            await Assert.ThrowsAsync<TaskCanceledException>(() => client.GenerateAsync(new LlmRequest("s", "u", []), cts.Token));
        Assert.False(breaker.IsOpen(AiSettings.Groq));
    }

    private sealed class CancelledLlm : ILlmClient
    {
        public string Provider => AiSettings.Groq;
        public string Model => "m";
        public Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            throw new TaskCanceledException();
    }

    private sealed class NoGroq : IGroqClient
    {
        public Task<GroqReply> AskAsync(string systemPrompt, string userMessage, IReadOnlyList<GroqMessage>? history = null) =>
            throw new NotSupportedException();
    }

    private static (LlmProviderSelector Selector, ProviderCircuitBreaker Breaker) Selector(bool geminiFreeTier, NutriPathDbContext db)
    {
        var breaker = new ProviderCircuitBreaker();
        var services = new ServiceCollection();
        services.AddSingleton(breaker);
        services.AddSingleton(new GroqLlmClient(new NoGroq(), "groq-model"));
        services.AddSingleton(new GeminiClient(new HttpClient(), Options.Create(new GeminiSettings { ApiKey = "test" }), NullLogger<GeminiClient>.Instance));
        var selector = new LlmProviderSelector(
            Options.Create(new AiSettings { Provider = AiSettings.Groq, FailoverEnabled = true }),
            Options.Create(new GeminiSettings { FreeTier = geminiFreeTier }), db, services.BuildServiceProvider());
        return (selector, breaker);
    }

    [Fact]
    public async Task AnOpenBreakerSendsRequestsToThePermittedFallback()
    {
        using var db = TestDb.Create();
        var user = TestDb.AddUser(db);
        var (selector, breaker) = Selector(geminiFreeTier: false, db);
        Assert.Equal(AiSettings.Groq, (await selector.SelectAsync(user.Id)).Provider);

        for (var i = 0; i < ProviderCircuitBreaker.FailureThreshold; i++) breaker.RecordFailure(AiSettings.Groq);
        Assert.Equal(AiSettings.Gemini, (await selector.SelectAsync(user.Id)).Provider);
    }

    [Fact]
    public async Task AnOpenBreakerNeverSendsARealUserToFreeTierGemini()
    {
        using var db = TestDb.Create();
        var user = TestDb.AddUser(db); // a real (non-synthetic) address
        var (selector, breaker) = Selector(geminiFreeTier: true, db);
        for (var i = 0; i < ProviderCircuitBreaker.FailureThreshold; i++) breaker.RecordFailure(AiSettings.Groq);
        Assert.Equal(AiSettings.Groq, (await selector.SelectAsync(user.Id)).Provider);
    }
}
