using System.Text.Json;
using System.Text.Json.Nodes;

namespace NutriPath.Api.Services.Llm;

/// <summary>
/// Checks a JSON value against the subset of JSON Schema NutriPath's task schemas use: type (or a
/// list of types), properties, required, additionalProperties: false, enum, items, minItems,
/// maxItems, minLength, maxLength, minimum and maximum. Errors name the path, e.g. "$.ingredients[2].unit".
/// </summary>
public static class JsonSchemaCheck
{
    public static List<string> Validate(JsonNode? value, JsonObject schema, int maxErrors = 20)
    {
        var errors = new List<string>();
        Check(value, schema, "$", errors, maxErrors);
        return errors;
    }

    private static void Check(JsonNode? value, JsonObject schema, string path, List<string> errors, int max)
    {
        if (errors.Count >= max) return;
        var types = schema["type"] switch
        {
            JsonValue v => [v.GetValue<string>()],
            JsonArray a => a.Select(t => t!.GetValue<string>()).ToArray(),
            _ => Array.Empty<string>(),
        };
        if (types.Length > 0 && !types.Any(t => Is(value, t)))
        {
            errors.Add($"{path}: expected {string.Join(" or ", types)}, got {Describe(value)}.");
            return;
        }
        if (value is null) return;

        if (schema["enum"] is JsonArray options && !options.Any(o => JsonNode.DeepEquals(o, value)))
            errors.Add($"{path}: must be one of {options.ToJsonString()}.");

        switch (value)
        {
            case JsonObject obj:
                var properties = schema["properties"] as JsonObject;
                if (schema["required"] is JsonArray required)
                    foreach (var name in required.Select(r => r!.GetValue<string>()))
                        if (!obj.ContainsKey(name)) errors.Add($"{path}: missing required property \"{name}\".");
                foreach (var (name, child) in obj)
                {
                    if (properties?[name] is JsonObject childSchema) Check(child, childSchema, $"{path}.{name}", errors, max);
                    else if (schema["additionalProperties"] is JsonValue extra && extra.GetValue<bool>() == false)
                        errors.Add($"{path}: unexpected property \"{name}\".");
                }
                break;
            case JsonArray array:
                if (schema["minItems"] is JsonValue minItems && array.Count < Limit(minItems))
                    errors.Add($"{path}: needs at least {minItems} items.");
                if (schema["maxItems"] is JsonValue maxItems && array.Count > Limit(maxItems))
                    errors.Add($"{path}: at most {maxItems} items.");
                if (schema["items"] is JsonObject itemSchema)
                    for (var i = 0; i < array.Count; i++) Check(array[i], itemSchema, $"{path}[{i}]", errors, max);
                break;
            case JsonValue scalar when scalar.TryGetValue<string>(out var text):
                if (schema["minLength"] is JsonValue minLength && text.Length < Limit(minLength))
                    errors.Add($"{path}: too short.");
                if (schema["maxLength"] is JsonValue maxLength && text.Length > Limit(maxLength))
                    errors.Add($"{path}: longer than {maxLength} characters.");
                break;
            case JsonValue scalar when Number(scalar) is { } number:
                if (schema["minimum"] is JsonValue min && number < Limit(min)) errors.Add($"{path}: must be at least {min}.");
                if (schema["maximum"] is JsonValue maxValue && number > Limit(maxValue)) errors.Add($"{path}: must be at most {maxValue}.");
                break;
        }
    }

    private static bool Is(JsonNode? value, string type) => type switch
    {
        "null" => value is null,
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value is JsonValue v && v.GetValueKind() == JsonValueKind.String,
        "boolean" => value is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "number" => value is JsonValue v && v.GetValueKind() == JsonValueKind.Number,
        "integer" => value is JsonValue v && v.GetValueKind() == JsonValueKind.Number && Number(v) is { } n && Math.Floor(n) == n,
        _ => true,
    };

    private static double? Number(JsonValue value) =>
        value.GetValueKind() == JsonValueKind.Number ? Limit(value) : null;

    /// <summary>A number from a parsed reply or a schema built in code (int, long, decimal or double).</summary>
    private static double Limit(JsonValue value) =>
        value.TryGetValue<double>(out var d) ? d
        : value.TryGetValue<int>(out var i) ? i
        : value.TryGetValue<long>(out var l) ? l
        : value.TryGetValue<decimal>(out var m) ? (double)m
        : throw new InvalidOperationException("Schema limit is not a number.");

    private static string Describe(JsonNode? value) => value switch
    {
        null => "null",
        JsonObject => "an object",
        JsonArray => "an array",
        JsonValue v => v.GetValueKind().ToString().ToLowerInvariant(),
    };
}

/// <summary>A validated structured reply, or why there isn't one.</summary>
public sealed record StructuredResult(
    JsonObject? Value,
    IReadOnlyList<string> Errors,
    string TemplateKey,
    string? Provider,
    string? Model,
    bool Corrected,
    int TotalTokens)
{
    public bool Succeeded => Value is not null;
    /// <summary>The reply hit the output token limit (incomplete JSON).</summary>
    public bool Truncated { get; init; }
}

/// <summary>
/// Runs a task template on a model and returns JSON that matches the task's schema, or the errors.
/// Works the same for every provider: the reply is parsed and validated here even when the provider
/// enforces the schema. One rewrite is requested when the reply is malformed, naming each problem;
/// the rewrite is validated with the same rules. The caller then applies its own business checks.
/// </summary>
public static class StructuredGeneration
{
    /// <param name="maxOutputTokens">The output reserve from the task's token budget (null: provider default).</param>
    /// <param name="ledger">Records each call; the rewrite is skipped when the request's limits don't allow it.</param>
    /// <param name="estimate">Counts a request's input tokens before sending (for the ledger).</param>
    public static async Task<StructuredResult> GenerateAsync(
        ILlmClient client, PromptTemplate template, string userMessage, string languageCode,
        Func<JsonObject, IEnumerable<string>>? businessRules = null, CancellationToken cancellationToken = default,
        int? maxOutputTokens = null, Tokens.TokenLedger? ledger = null, Func<LlmRequest, int>? estimate = null, string stage = "initial")
    {
        if (template.Schema is null) throw new InvalidOperationException($"{template.Key} has no output schema.");
        var capabilities = ModelCapabilityRegistry.For(client);
        var request = template.Request(languageCode, capabilities, userMessage) with { MaxOutputTokens = maxOutputTokens };

        var first = await client.GenerateAsync(request, cancellationToken);
        ledger?.Record(stage, first, estimate?.Invoke(request) ?? 0);
        var (value, errors) = Check(first.Text, template.Schema, businessRules);
        if (value is not null)
            return new(value, [], template.Key, first.Provider, first.Model, false, first.TotalTokens);
        // A reply cut off at the output limit is incomplete, not merely malformed: say so, so the
        // caller can split the input instead of asking for the same long reply again.
        if (first.Truncated)
            return new(null, [TruncatedError], template.Key, first.Provider, first.Model, false, first.TotalTokens) { Truncated = true };

        var rewrite = request with { UserMessage = userMessage + Feedback(errors) };
        var rewriteInput = estimate?.Invoke(rewrite) ?? 0;
        if (ledger is not null && !ledger.CanAfford(rewriteInput, maxOutputTokens ?? 0, out _))
            return new(null, errors, template.Key, first.Provider, first.Model, false, first.TotalTokens);

        LlmResponse second;
        try
        {
            second = await client.GenerateAsync(rewrite, cancellationToken);
            ledger?.Record("correction", second, rewriteInput);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new(null, errors, template.Key, first.Provider, first.Model, false, first.TotalTokens);
        }
        var (fixedValue, fixedErrors) = Check(second.Text, template.Schema, businessRules);
        return new(fixedValue, second.Truncated && fixedValue is null ? [TruncatedError] : fixedErrors, template.Key, second.Provider, second.Model,
            fixedValue is not null, first.TotalTokens + second.TotalTokens) { Truncated = second.Truncated && fixedValue is null };
    }

    public const string TruncatedError = "The reply was cut off at the output token limit, so its JSON is incomplete.";

    /// <summary>Parses (tolerating a markdown fence or text around the object) and validates.</summary>
    public static (JsonObject? Value, List<string> Errors) Check(
        string text, JsonObject schema, Func<JsonObject, IEnumerable<string>>? businessRules = null)
    {
        var json = ExtractObject(text);
        if (json is null) return (null, ["The reply was not a JSON object."]);
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return (null, ["The reply was not valid JSON."]);
        }
        if (node is not JsonObject obj) return (null, ["The reply was not a JSON object."]);
        var errors = JsonSchemaCheck.Validate(obj, schema);
        if (errors.Count == 0 && businessRules is not null) errors.AddRange(businessRules(obj));
        return errors.Count == 0 ? (obj, errors) : (null, errors);
    }

    internal static string? ExtractObject(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : null;
    }

    private static string Feedback(IEnumerable<string> errors) =>
        "\n\nYOUR PREVIOUS REPLY WAS REJECTED BY VALIDATION:\n- " + string.Join("\n- ", errors.Take(10)) +
        "\nReply again with one corrected JSON object that follows the schema and every rule above.";
}
