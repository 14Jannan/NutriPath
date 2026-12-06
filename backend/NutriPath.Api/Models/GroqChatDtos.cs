using System.Text.Json.Serialization;

namespace NutriPath.Api.Models;

// Groq mirrors OpenAI's chat completions request/response shape, so these
// DTOs are "OpenAI format" — a typed HttpClient is simpler than an SDK
// dependency for a single endpoint.

public class GroqChatRequest
{
    [JsonPropertyName("response_format")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GroqResponseFormat? ResponseFormat { get; set; }
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("messages")]
    public List<GroqMessage> Messages { get; set; } = new();

    [JsonPropertyName("temperature")]
    public double Temperature { get; set; } = 0.4; // lower = more consistent, less "creative" with numbers

    /// <summary>Output limit for this call, reasoning included (set from the task's token budget).</summary>
    [JsonPropertyName("max_completion_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxCompletionTokens { get; set; }
}

public record GroqResponseFormat([property: JsonPropertyName("type")] string Type);

public class GroqMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty; // "system", "user", or "assistant"

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;
}

public class GroqChatResponse
{
    [JsonPropertyName("choices")]
    public List<GroqChoice> Choices { get; set; } = new();

    [JsonPropertyName("usage")]
    public GroqUsage? Usage { get; set; }
}

public class GroqUsage
{
    [JsonPropertyName("total_tokens")]
    public int TotalTokens { get; set; }

    [JsonPropertyName("prompt_tokens")]
    public int? PromptTokens { get; set; }

    [JsonPropertyName("completion_tokens")]
    public int? CompletionTokens { get; set; }

    [JsonPropertyName("completion_tokens_details")]
    public GroqCompletionDetails? CompletionDetails { get; set; }
}

public class GroqCompletionDetails
{
    [JsonPropertyName("reasoning_tokens")]
    public int? ReasoningTokens { get; set; }
}

/// <summary>The model's answer and how many tokens (prompt + answer) it cost.</summary>
public record GroqReply(string Text, int TotalTokens, int? InputTokens = null, int? OutputTokens = null,
    int? ReasoningTokens = null, bool Truncated = false);

/// <summary>One chat-completion call: the prompt, earlier turns, JSON mode and the output limit.</summary>
public sealed record GroqCall(string SystemPrompt, string UserMessage, IReadOnlyList<GroqMessage> History, bool Json,
    int? MaxCompletionTokens = null);

public class GroqChoice
{
    [JsonPropertyName("message")]
    public GroqMessage Message { get; set; } = new();

    [JsonPropertyName("finish_reason")]
    public string? FinishReason { get; set; }
}
