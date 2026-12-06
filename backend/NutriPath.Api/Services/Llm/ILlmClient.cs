namespace NutriPath.Api.Services.Llm;

/// <summary>One earlier turn of the conversation. Role is "user" or "assistant".</summary>
public sealed record LlmMessage(string Role, string Content);

/// <param name="SystemPrompt">Instructions the model must follow.</param>
/// <param name="UserMessage">The current turn: structured data, evidence and the question.</param>
/// <param name="History">Earlier turns, oldest first.</param>
/// <param name="JsonSchema">When set, the reply must be JSON matching this schema.</param>
/// <param name="MaxOutputTokens">
/// Output tokens reserved for this call by its token budget (reasoning included). Null leaves the
/// provider's configured default.
/// </param>
public sealed record LlmRequest(
    string SystemPrompt,
    string UserMessage,
    IReadOnlyList<LlmMessage> History,
    object? JsonSchema = null,
    int? MaxOutputTokens = null);

/// <summary>The model's text and the tokens it cost (prompt + output, including thinking).</summary>
/// <param name="OutputTokens">Output tokens including any reasoning or thinking tokens, as billed.</param>
/// <param name="ReasoningTokens">The reasoning part of the output, when the provider reports it.</param>
/// <param name="Truncated">The reply stopped at the output limit, so it is incomplete.</param>
public sealed record LlmResponse(string Text, int TotalTokens, string Provider, string Model,
    int? InputTokens = null, int? OutputTokens = null, int? ReasoningTokens = null, bool Truncated = false);

/// <summary>A chat-completion provider (Gemini, Groq).</summary>
public interface ILlmClient
{
    string Provider { get; }
    string Model { get; }

    /// <summary>
    /// Throws <see cref="HttpRequestException"/> or <see cref="TaskCanceledException"/> when the provider
    /// is unavailable; <see cref="LlmRateLimitedException"/> when it keeps rate-limiting after retries.
    /// </summary>
    Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken cancellationToken = default);
}

/// <summary>The provider rejected the request with HTTP 429 after all retries.</summary>
public sealed class LlmRateLimitedException(TimeSpan? retryAfter)
    : HttpRequestException("The AI provider is rate limiting requests.", null, System.Net.HttpStatusCode.TooManyRequests)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>No provider is permitted to process this user's data under the current configuration.</summary>
public sealed class LlmProviderNotPermittedException(string reason) : Exception(reason);
