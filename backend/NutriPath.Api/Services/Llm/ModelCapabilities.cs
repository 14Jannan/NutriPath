using NutriPath.Api.Models;
using NutriPath.Api.Services.Llm.Tokens;

namespace NutriPath.Api.Services.Llm;

/// <summary>How a model can be made to return JSON.</summary>
public enum StructuredOutputMode
{
    /// <summary>No provider-side JSON support: the schema goes in the prompt and the reply is validated.</summary>
    PromptOnly,
    /// <summary>The provider guarantees syntactically valid JSON, but not its shape (Groq json_object).</summary>
    JsonMode,
    /// <summary>The provider constrains the reply to a JSON schema (Gemini responseJsonSchema).</summary>
    JsonSchema,
}

/// <summary>
/// What NutriPath relies on a model for. Prompts and requests are shaped from these, never from
/// the model's name, so switching models changes behaviour only where capabilities differ.
/// Every reply is validated by the backend whatever the mode.
/// </summary>
/// <param name="Known">False for a model not in the registry: conservative defaults are used.</param>
/// <param name="ContextTokens">Provider context window (input and output together).</param>
/// <param name="MaxOutputTokens">Most output tokens the provider allows per reply, reasoning included.</param>
/// <param name="TokenCounting">How input tokens are counted before sending.</param>
/// <param name="ReasoningReserveTokens">
/// Extra output tokens reserved for hidden reasoning or "thinking", which these providers count
/// against the output limit. 0 for models that don't reason before answering.
/// </param>
public sealed record ModelCapabilities(
    string Provider,
    string ModelPrefix,
    StructuredOutputMode StructuredOutput,
    bool ToolCalling,
    int ContextTokens,
    int MaxOutputTokens,
    bool Known,
    string Notes,
    TokenCountingStrategy TokenCounting = TokenCountingStrategy.ConservativeEstimate,
    int ReasoningReserveTokens = 0,
    string Reasoning = "none")
{
    /// <summary>Whether the schema must be written into the prompt (the provider won't enforce its shape).</summary>
    public bool SchemaInPrompt => StructuredOutput != StructuredOutputMode.JsonSchema;
}

/// <summary>
/// The models NutriPath has been configured and tested against, and the capabilities its adapters
/// use. Matching is by longest model-name prefix within a provider. A model that matches nothing
/// gets the conservative defaults (schema in prompt, no tool calling) and is marked unknown, so it
/// still works but is flagged for evaluation before activation.
/// </summary>
public static class ModelCapabilityRegistry
{
    // Reasoning reserves: Gemini 3 and 2.5 count thinking tokens against maxOutputTokens (NutriPath
    // sends thinkingLevel "low"); gpt-oss counts its reasoning in completion tokens. The reserves are
    // headroom, not measurements: compare them with the reasoning tokens shown in the admin portal.
    private static readonly ModelCapabilities[] Entries =
    [
        new(AiSettings.Gemini, "gemini-3", StructuredOutputMode.JsonSchema, ToolCalling: true, 1_000_000, 8192, true,
            "Schema-constrained output via responseJsonSchema.", TokenCountingStrategy.ConservativeEstimate, 512,
            "Thinking tokens count against maxOutputTokens."),
        new(AiSettings.Gemini, "gemini-2.5", StructuredOutputMode.JsonSchema, ToolCalling: true, 1_000_000, 8192, true,
            "Schema-constrained output via responseJsonSchema.", TokenCountingStrategy.ConservativeEstimate, 512,
            "Thinking tokens count against maxOutputTokens."),
        new(AiSettings.Gemini, "gemini-2.0", StructuredOutputMode.JsonSchema, ToolCalling: true, 1_000_000, 8192, true,
            "Schema-constrained output via responseJsonSchema.", TokenCountingStrategy.ConservativeEstimate, 0, "none"),
        // NutriPath's Groq adapter uses json_object mode for every model, so the shape is validated by the backend.
        new(AiSettings.Groq, "llama-3.3-70b", StructuredOutputMode.JsonMode, ToolCalling: true, 131_072, 8192, true,
            "JSON mode (json_object); shape stated in the prompt and validated."),
        new(AiSettings.Groq, "llama-3.1-8b", StructuredOutputMode.JsonMode, ToolCalling: true, 131_072, 8192, true,
            "Small model: JSON mode; weaker multilingual quality, evaluate before use for Tamil or Sinhala."),
        new(AiSettings.Groq, "openai/gpt-oss", StructuredOutputMode.JsonMode, ToolCalling: true, 131_072, 8192, true,
            "JSON mode (json_object) through NutriPath's adapter.", TokenCountingStrategy.O200k, 1024,
            "Reasoning tokens count as completion tokens."),
        new(AiSettings.Groq, "meta-llama/llama-4", StructuredOutputMode.JsonMode, ToolCalling: true, 131_072, 8192, true,
            "JSON mode (json_object)."),
    ];

    public static IReadOnlyList<ModelCapabilities> All => Entries;

    public static ModelCapabilities Resolve(string provider, string model)
    {
        var name = (model ?? "").Trim().ToLowerInvariant();
        var match = Entries
            .Where(e => string.Equals(e.Provider, provider, StringComparison.OrdinalIgnoreCase) && name.StartsWith(e.ModelPrefix, StringComparison.Ordinal))
            .MaxBy(e => e.ModelPrefix.Length);
        if (match is not null) return match with { ModelPrefix = name };

        // Unknown model: rely on nothing the provider might not do. Gemini's API takes a schema for any
        // generateContent model, but an unlisted model hasn't been evaluated, so don't assume it.
        var json = string.Equals(provider, AiSettings.Groq, StringComparison.OrdinalIgnoreCase)
            ? StructuredOutputMode.JsonMode : StructuredOutputMode.PromptOnly;
        return new ModelCapabilities(provider, name, json, ToolCalling: false, 32_000, 2048, Known: false,
            "Not in the capability registry: conservative defaults. Run the evaluation suite before activating it.",
            TokenCountingStrategy.ConservativeEstimate, 512, "Unknown: output headroom reserved in case it reasons.");
    }

    public static ModelCapabilities For(ILlmClient client) => Resolve(client.Provider, client.Model);
}
