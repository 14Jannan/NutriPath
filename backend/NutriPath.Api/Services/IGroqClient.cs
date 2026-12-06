using NutriPath.Api.Models;

namespace NutriPath.Api.Services;

public interface IGroqClient
{
    /// <summary>
    /// Sends one question to the model. <paramref name="history"/> holds earlier turns of the
    /// conversation, oldest first, so follow-up questions make sense.
    /// </summary>
    Task<GroqReply> AskAsync(string systemPrompt, string userMessage, IReadOnlyList<GroqMessage>? history = null);
    Task<GroqReply> AskJsonAsync(string systemPrompt, string userMessage, IReadOnlyList<GroqMessage> history) =>
        AskAsync(systemPrompt, userMessage, history);

    /// <summary>One call with an output limit. Implementations without limits fall back to the calls above.</summary>
    Task<GroqReply> AskAsync(GroqCall call, CancellationToken cancellationToken = default) =>
        call.Json ? AskJsonAsync(call.SystemPrompt, call.UserMessage, call.History)
            : AskAsync(call.SystemPrompt, call.UserMessage, call.History);
}
