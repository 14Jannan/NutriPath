using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using NutriPath.Api.Models;

namespace NutriPath.Api.Services;

public class GroqClient : IGroqClient
{
    private readonly HttpClient _httpClient;
    private readonly GroqSettings _settings;
    private readonly ILogger<GroqClient> _logger;
    private readonly Admin.IProviderCredentialStore? _credentials;

    public GroqClient(HttpClient httpClient, IOptions<GroqSettings> settings, ILogger<GroqClient> logger,
        Admin.IProviderCredentialStore? credentials = null)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
        _credentials = credentials;
        _httpClient.BaseAddress = new Uri(_settings.BaseUrl);
    }

    public Task<GroqReply> AskAsync(string systemPrompt, string userMessage, IReadOnlyList<GroqMessage>? history = null) =>
        AskAsync(new GroqCall(systemPrompt, userMessage, history ?? [], false));

    public Task<GroqReply> AskJsonAsync(string systemPrompt, string userMessage, IReadOnlyList<GroqMessage> history) =>
        AskAsync(new GroqCall(systemPrompt, userMessage, history, true));

    /// <summary>Test seam: replaces Task.Delay between rate-limit retries.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    public async Task<GroqReply> AskAsync(GroqCall call, CancellationToken cancellationToken = default)
    {
        var messages = new List<GroqMessage> { new() { Role = "system", Content = call.SystemPrompt } };
        messages.AddRange(call.History);
        messages.Add(new GroqMessage { Role = "user", Content = call.UserMessage });

        var request = new GroqChatRequest
        {
            Model = _settings.Model, Messages = messages,
            ResponseFormat = call.Json ? new GroqResponseFormat("json_object") : null,
            MaxCompletionTokens = call.MaxCompletionTokens is { } max ? Math.Clamp(max, 64, 32_768) : null,
        };

        // The key is resolved per request, so a key replaced in the admin portal applies at once.
        var apiKey = _credentials is null
            ? _settings.ApiKey
            : await _credentials.GetActiveCredentialAsync(Admin.ExternalProviders.Groq, CancellationToken.None);

        var attempts = Math.Clamp(_settings.MaxAttempts, 1, 4);
        var maxDelay = TimeSpan.FromSeconds(Math.Clamp(_settings.MaxRetryDelaySeconds, 0, 30));
        for (var attempt = 1; ; attempt++)
        {
            // Relative path, no leading slash — a leading "/" would replace
            // BaseAddress's "/openai/v1/" path instead of appending to it.
            using var message = new HttpRequestMessage(HttpMethod.Post, "chat/completions") { Content = JsonContent.Create(request) };
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey ?? "");
            using var response = await _httpClient.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode)
                _logger.LogWarning("Groq chat completion returned HTTP {StatusCode} on attempt {Attempt}.", (int)response.StatusCode, attempt);

            // Rate limited: wait for Groq's hint (or a short backoff) and retry, a bounded number of
            // times. A hint longer than the allowed wait means a long quota window: give up now.
            if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            {
                var hint = response.Headers.RetryAfter?.Delta;
                var wait = hint ?? Llm.GeminiClient.Backoff(attempt, maxDelay);
                if (attempt >= attempts || wait > maxDelay) throw new Llm.LlmRateLimitedException(hint);
                await Delay(wait, cancellationToken);
                continue;
            }

            // Fail fast on a bad key or outage, rather than crashing
            // confusingly later when the parsed result turns out to be null.
            response.EnsureSuccessStatusCode();

            var result = await response.Content.ReadFromJsonAsync<GroqChatResponse>(cancellationToken);
            var choice = result?.Choices.FirstOrDefault();
            var text = choice?.Message.Content ?? "I couldn't generate a response right now.";
            var truncated = choice?.FinishReason == "length";
            if (truncated)
                _logger.LogWarning("Groq reply hit the output token limit ({OutputTokens} tokens, {ReasoningTokens} reasoning).",
                    result?.Usage?.CompletionTokens, result?.Usage?.CompletionDetails?.ReasoningTokens);

            // If Groq ever omits usage, estimate ~4 characters per token so the
            // limit still applies.
            var tokens = result?.Usage?.TotalTokens
                ?? (messages.Sum(m => m.Content.Length) + text.Length) / 4;
            return new GroqReply(text, tokens, result?.Usage?.PromptTokens, result?.Usage?.CompletionTokens,
                result?.Usage?.CompletionDetails?.ReasoningTokens, truncated);
        }
    }
}
