using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NutriPath.Api.Data;
using NutriPath.Api.DTOs;
using NutriPath.Api.Models;
using NutriPath.Api.Services;
using NutriPath.Api.Services.Llm;
using NutriPath.Api.Services.Multilingual;

namespace NutriPath.Api.Tests;

public class AiToolTests
{
    private sealed class FixedContext : IAiContextBuilder
    {
        public Task<string> BuildContextAsync(Guid userId, string userQuestion, ClientClock clock) => Task.FromResult("""{"todaySoFar":{"calories":900}}""");
    }

    private sealed class NoRetrieval : IKnowledgeRetrievalService
    {
        public Task EnsureIndexBuiltAsync() => Task.CompletedTask;
        public List<KnowledgeChunk> Search(string query, int topK) => [];
    }

    private static readonly ClientClock Clock = new(new DateOnly(2026, 12, 5), new DateTimeOffset(2026, 12, 5, 19, 0, 0, TimeSpan.FromHours(5.5)));

    private static async Task<(NutriPathDbContext Db, User User, RecipeDetailDto Recipe)> SetupAsync()
    {
        var db = TestDb.Create();
        var user = TestDb.AddUser(db);
        var chicken = TestDb.AddFood(db, "Chicken, raw", 120, 22, 0, 3, 0, 0, 50);
        var rice = TestDb.AddFood(db, "Rice, raw", 360, 7, 80, 1, 1, 0, 5);
        foreach (var food in new[] { chicken, rice })
            (food.SaturatedFatGrams, food.TransFatGrams, food.AddedSugarGrams) = (0.5m, 0m, 0m);
        db.SaveChanges();
        // 600 + 1080 = 1680 kcal, 4 servings of 1,200 g: 420 kcal per serving, 140 per 100 g.
        var recipe = await new RecipeService(db).CreateAsync(user.Id, new RecipeInput("Chicken rice", 4,
        [
            new RecipeIngredientInput(chicken.Id, "chicken", 500, "g", "raw"),
            new RecipeIngredientInput(rice.Id, "rice", 300, "g", "raw"),
        ], FinalCookedWeightGrams: 1200));
        return (db, user, recipe);
    }

    private static string Answer(string text) =>
        JsonSerializer.Serialize(new { answer = text, sourceIds = Array.Empty<Guid>(), insufficientEvidence = false });

    [Theory]
    [InlineData("how many calories in 1.5 servings of chicken rice", 1.5, null)]
    [InlineData("I ate 250g of chicken rice", null, 250.0)]
    [InlineData("200 grams of it?", null, 200.0)]
    [InlineData("half a plate of chicken rice", 0.5, null)]
    [InlineData("2 bowls", 2.0, null)]
    [InlineData("is chicken rice healthy", null, null)]
    public void PortionsAreReadFromTheQuestion(string question, double? servings, double? grams)
    {
        var (s, g) = AiToolbox.PortionIn(question);
        Assert.Equal(servings is null ? null : (decimal)servings, s);
        Assert.Equal(grams is null ? null : (decimal)grams, g);
    }

    [Fact]
    public async Task ANamedRecipeIsLookedUpWithTheBackendsPortion()
    {
        var (db, user, recipe) = await SetupAsync();
        using var _ = db;
        var calls = await new AiToolbox(new RecipeService(db)).RouteAsync(user.Id, "How many calories in 1.5 servings of my CHICKEN RICE?", default);

        var call = Assert.Single(calls);
        Assert.Null(call.Error);
        Assert.Equal("router", call.Origin);
        var result = call.Result!.AsObject();
        Assert.Equal(420m, result["perServing"]!["calories (kcal)"]!.GetValue<decimal>());
        Assert.Equal(140m, result["per100g"]!["calories (kcal)"]!.GetValue<decimal>());
        Assert.Equal(630m, result["portion"]!["nutrients"]!["calories (kcal)"]!.GetValue<decimal>());
        Assert.Equal("complete", result["completeness"]!.GetValue<string>());
    }

    [Fact]
    public async Task OtherUsersRecipesAndDeletedOnesAreNeverReturned()
    {
        var (db, owner, recipe) = await SetupAsync();
        using var _ = db;
        var other = TestDb.AddUser(db);
        var toolbox = new AiToolbox(new RecipeService(db));

        Assert.Empty(await toolbox.RouteAsync(other.Id, "calories in chicken rice", default));
        var direct = await toolbox.RunAsync(other.Id, "saved_recipe_nutrition",
            new JsonObject { ["recipeId"] = recipe.Id.ToString(), ["servings"] = null, ["cookedGrams"] = null }, "planner", default);
        Assert.Equal("Not found.", direct.Error);
        Assert.Null(direct.Result);

        await new RecipeService(db).DeleteAsync(owner.Id, recipe.Id);
        Assert.Empty(await toolbox.RouteAsync(owner.Id, "calories in chicken rice", default));
    }

    [Fact]
    public async Task CallsAreValidatedAgainstTheAllowList()
    {
        var (db, user, recipe) = await SetupAsync();
        using var _ = db;
        var toolbox = new AiToolbox(new RecipeService(db));

        Assert.Equal("Unknown tool.", (await toolbox.RunAsync(user.Id, "delete_recipe", [], "planner", default)).Error);
        var extra = await toolbox.RunAsync(user.Id, "find_saved_recipes", new JsonObject { ["name"] = "rice", ["sql"] = "drop table" }, "planner", default);
        Assert.Contains("unexpected property", extra.Error);
        var tooBig = await toolbox.RunAsync(user.Id, "saved_recipe_nutrition",
            new JsonObject { ["recipeId"] = recipe.Id.ToString(), ["servings"] = 1000, ["cookedGrams"] = null }, "planner", default);
        Assert.Contains("at most 100", tooBig.Error);
    }

    [Fact]
    public async Task ThePlannerRunsOnlyValidCallsAndCountsItsTokens()
    {
        var (db, user, recipe) = await SetupAsync();
        using var _ = db;
        var plan = JsonSerializer.Serialize(new
        {
            calls = new[]
            {
                new { tool = "find_saved_recipes", arguments = "{\"name\":\"chicken\"}" },
                new { tool = "saved_recipe_nutrition", arguments = "not json" },
            },
        });
        var llm = new QueueLlm("Gemini", "gemini-3.1-flash-lite", plan);
        var (calls, tokens) = await new AiToolbox(new RecipeService(db)).PlanAsync(user.Id, llm, "what's in my chicken dish?", "en", default);

        Assert.Equal(2, calls.Count);
        Assert.Equal("Chicken rice", calls[0].Result!.AsArray()[0]!["name"]!.GetValue<string>());
        Assert.Equal("Arguments were not a JSON object.", calls[1].Error);
        Assert.Equal(50, tokens);
        Assert.Contains("<<<\nwhat's in my chicken dish?\n>>>", llm.Requests[0].UserMessage);
    }

    [Fact]
    public async Task AnInvalidPlanMeansNoToolsRatherThanAnError()
    {
        var (db, user, _) = await SetupAsync();
        using var __ = db;
        var llm = new QueueLlm("Gemini", "gemini-3.1-flash-lite", """{"calls":[{"tool":"drop_tables","arguments":"{}"}]}""");
        var (calls, _) = await new AiToolbox(new RecipeService(db)).PlanAsync(user.Id, llm, "x", "en", default);
        Assert.Empty(calls);
        Assert.Equal(2, llm.Requests.Count); // one rewrite was asked for, then given up
    }

    private static AiService Chat(NutriPathDbContext db, ILlmClient llm) =>
        new(new FixedContext(), new NoRetrieval(), new FixedLlmProviderSelector(llm), new LanguageResolver(),
            Options.Create(new AiSettings()), db, AiServiceTests.Protector, tools: new AiToolbox(new RecipeService(db)));

    [Fact]
    public async Task TheAssistantQuotesTheBackendsRecipeFigures()
    {
        var (db, user, _) = await SetupAsync();
        using var __ = db;
        var llm = new QueueLlm("Gemini", "gemini-3.1-flash-lite", Answer("1.5 servings of **Chicken rice** is **630 kcal** (420 kcal per serving)."));
        var reply = await Chat(db, llm).ChatAsync(user.Id, "How many calories in 1.5 servings of chicken rice?", Clock);

        Assert.Equal("1.5 servings of **Chicken rice** is **630 kcal** (420 kcal per serving).", reply.Answer);
        Assert.Contains("\"toolResults\"", llm.Requests[0].UserMessage);
        // The tool-results rule is a prompt module: sent with tool results, and numbered after the core rules.
        Assert.Matches(@"\d+\) ""toolResults"" holds", llm.Requests[0].SystemPrompt);
    }

    [Fact]
    public async Task AFigureTheModelWorkedOutItselfIsRejected()
    {
        var (db, user, _) = await SetupAsync();
        using var __ = db;
        // 2.5 servings were never calculated by the backend, so 1050 kcal isn't in the data.
        var llm = new QueueLlm("Gemini", "gemini-3.1-flash-lite", Answer("That would be about **1050 kcal**."));
        var reply = await Chat(db, llm).ChatAsync(user.Id, "calories in chicken rice if I eat a lot?", Clock);
        Assert.Equal(GroundedNutritionAnswer.Unverified("en"), reply.Answer);
    }
}
