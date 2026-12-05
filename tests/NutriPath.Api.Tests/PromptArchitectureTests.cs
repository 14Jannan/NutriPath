using System.Net;
using System.Text.Json.Nodes;
using NutriPath.Api.Services.Llm;

namespace NutriPath.Api.Tests;

/// <summary>A model that returns scripted replies in order (the last one repeats) and records requests.</summary>
public sealed class QueueLlm(string provider, string model, params string[] replies) : ILlmClient
{
    public List<LlmRequest> Requests { get; } = [];
    public string Provider => provider;
    public string Model => model;

    public Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        var reply = replies[Math.Min(Requests.Count - 1, replies.Length - 1)];
        if (reply == "503") throw new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable);
        return Task.FromResult(new LlmResponse(reply, 50, Provider, Model));
    }
}

public class ModelCapabilityTests
{
    [Theory]
    [InlineData("Gemini", "gemini-3.1-flash-lite", StructuredOutputMode.JsonSchema)]
    [InlineData("Gemini", "gemini-2.5-flash", StructuredOutputMode.JsonSchema)]
    [InlineData("Groq", "llama-3.3-70b-versatile", StructuredOutputMode.JsonMode)]
    [InlineData("Groq", "openai/gpt-oss-120b", StructuredOutputMode.JsonMode)]
    public void KnownModelsResolveByPrefix(string provider, string model, StructuredOutputMode expected)
    {
        var caps = ModelCapabilityRegistry.Resolve(provider, model);
        Assert.True(caps.Known);
        Assert.Equal(expected, caps.StructuredOutput);
        Assert.Equal(model, caps.ModelPrefix);
    }

    [Fact]
    public void UnknownModelsGetConservativeDefaults()
    {
        var gemini = ModelCapabilityRegistry.Resolve("Gemini", "gemini-9-ultra");
        Assert.False(gemini.Known);
        Assert.Equal(StructuredOutputMode.PromptOnly, gemini.StructuredOutput);
        Assert.False(gemini.ToolCalling);
        var groq = ModelCapabilityRegistry.Resolve("Groq", "some-new-model");
        Assert.Equal(StructuredOutputMode.JsonMode, groq.StructuredOutput);
        Assert.True(groq.SchemaInPrompt);
    }
}

public class PromptTemplateTests
{
    private static readonly PromptTemplate Recipe = PromptLibrary.Get(PromptLibrary.RecipeExtraction);

    [Fact]
    public void TemplatesAreAssembledFromSharedComponents()
    {
        var prompt = Recipe.SystemPrompt("ta", ModelCapabilityRegistry.Resolve("Gemini", "gemini-3.1-flash-lite"));
        Assert.Contains(PromptComponents.UntrustedInput.Trim(), prompt);
        Assert.Contains(PromptComponents.AllergySafety.Trim(), prompt);
        Assert.Contains(PromptComponents.NoInventedNumbers.Trim(), prompt);
        Assert.Contains("Write free-text fields in Tamil", prompt);
        Assert.Equal("recipe-extraction@1", Recipe.Key);
    }

    [Fact]
    public void TheSchemaGoesWhereTheModelCanUseIt()
    {
        var schemaModel = ModelCapabilityRegistry.Resolve("Gemini", "gemini-3.1-flash-lite");
        var jsonMode = ModelCapabilityRegistry.Resolve("Groq", "llama-3.3-70b-versatile");
        var promptOnly = ModelCapabilityRegistry.Resolve("Gemini", "unlisted-model");

        var a = Recipe.Request("en", schemaModel, "x");
        Assert.NotNull(a.JsonSchema);
        Assert.DoesNotContain("\"additionalProperties\"", a.SystemPrompt); // enforced by the provider instead

        var b = Recipe.Request("en", jsonMode, "x");
        Assert.NotNull(b.JsonSchema); // turns on JSON mode
        Assert.Contains("\"additionalProperties\"", b.SystemPrompt);

        var c = Recipe.Request("en", promptOnly, "x");
        Assert.Null(c.JsonSchema);
        Assert.Contains("\"additionalProperties\"", c.SystemPrompt);
    }

    [Fact]
    public void FingerprintsAreStableAndEveryTemplateIsRegisteredOnce()
    {
        Assert.Equal(Recipe.Fingerprint, PromptLibrary.Get(PromptLibrary.RecipeExtraction).Fingerprint);
        Assert.Matches("^[0-9a-f]{12}$", Recipe.Fingerprint);
        Assert.Equal(PromptLibrary.All.Count, PromptLibrary.All.Select(t => t.Id).Distinct().Count());
        foreach (var template in PromptLibrary.All)
            foreach (var component in template.ComponentNames)
                Assert.Contains(component, PromptLibrary.ComponentNames);
    }
}

public class StructuredOutputTests
{
    private static readonly JsonObject Schema = JsonNode.Parse("""
        {"type":"object","additionalProperties":false,"required":["name","qty","unit","tags"],
         "properties":{"name":{"type":"string","maxLength":5},"qty":{"type":["number","null"],"minimum":0},
           "unit":{"type":["string","null"],"enum":["g","ml",null]},
           "tags":{"type":"array","maxItems":2,"items":{"type":"string"}}}}
        """)!.AsObject();

    [Fact]
    public void ValidValuesPass()
    {
        Assert.Empty(JsonSchemaCheck.Validate(JsonNode.Parse("""{"name":"rice","qty":null,"unit":null,"tags":[]}"""), Schema));
        Assert.Empty(JsonSchemaCheck.Validate(JsonNode.Parse("""{"name":"rice","qty":2.5,"unit":"g","tags":["a"]}"""), Schema));
    }

    [Theory]
    [InlineData("""{"name":"rice","qty":1,"unit":"g"}""", "missing required property \"tags\"")]
    [InlineData("""{"name":"rice","qty":1,"unit":"cup","tags":[]}""", "$.unit: must be one of")]
    [InlineData("""{"name":"rice","qty":-1,"unit":"g","tags":[]}""", "$.qty: must be at least 0")]
    [InlineData("""{"name":"rice","qty":"1","unit":"g","tags":[]}""", "$.qty: expected number or null")]
    [InlineData("""{"name":"basmati","qty":1,"unit":"g","tags":[]}""", "$.name: longer than 5")]
    [InlineData("""{"name":"rice","qty":1,"unit":"g","tags":["a","b","c"]}""", "$.tags: at most 2")]
    [InlineData("""{"name":"rice","qty":1,"unit":"g","tags":[],"calories":300}""", "unexpected property \"calories\"")]
    public void ViolationsAreNamedByPath(string json, string expected) =>
        Assert.Contains(JsonSchemaCheck.Validate(JsonNode.Parse(json), Schema), e => e.Contains(expected));

    private static PromptTemplate Template() => new("test", 1, "test", ["identity"], "Do it.", Schema);

    [Fact]
    public async Task AValidReplyIsReturnedWithoutARetry()
    {
        var llm = new QueueLlm("Groq", "llama-3.3-70b-versatile", "```json\n{\"name\":\"rice\",\"qty\":1,\"unit\":\"g\",\"tags\":[]}\n```");
        var result = await StructuredGeneration.GenerateAsync(llm, Template(), "input", "en");
        Assert.True(result.Succeeded);
        Assert.False(result.Corrected);
        Assert.Single(llm.Requests);
        Assert.Equal("test@1", result.TemplateKey);
    }

    [Fact]
    public async Task AMalformedReplyIsRewrittenOnceWithTheProblemsNamed()
    {
        var llm = new QueueLlm("Gemini", "gemini-3.1-flash-lite",
            """{"name":"rice","qty":1,"unit":"cup","tags":[]}""",
            """{"name":"rice","qty":1,"unit":"g","tags":[]}""");
        var result = await StructuredGeneration.GenerateAsync(llm, Template(), "input", "en");
        Assert.True(result.Succeeded);
        Assert.True(result.Corrected);
        Assert.Contains("$.unit: must be one of", llm.Requests[1].UserMessage);
        Assert.Equal(100, result.TotalTokens);
    }

    [Fact]
    public async Task TwoBadRepliesFailWithErrorsAndBusinessRulesApply()
    {
        var llm = new QueueLlm("Gemini", "gemini-3.1-flash-lite", "not json at all");
        var failed = await StructuredGeneration.GenerateAsync(llm, Template(), "input", "en");
        Assert.False(failed.Succeeded);
        Assert.Equal(2, llm.Requests.Count);
        Assert.NotEmpty(failed.Errors);

        var rules = new QueueLlm("Gemini", "gemini-3.1-flash-lite", """{"name":"rice","qty":0,"unit":"g","tags":[]}""");
        var rejected = await StructuredGeneration.GenerateAsync(rules, Template(), "input", "en",
            obj => obj["qty"]!.GetValue<double>() == 0 ? ["qty can't be zero"] : []);
        Assert.False(rejected.Succeeded);
        Assert.Contains("qty can't be zero", rejected.Errors);
    }

    [Fact]
    public async Task AnOutageDuringTheRewriteKeepsTheFirstErrors()
    {
        var llm = new QueueLlm("Gemini", "gemini-3.1-flash-lite", "{}", "503");
        var result = await StructuredGeneration.GenerateAsync(llm, Template(), "input", "en");
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, e => e.Contains("missing required property"));
    }
}
