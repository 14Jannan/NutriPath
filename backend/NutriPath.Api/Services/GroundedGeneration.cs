using NutriPath.Api.Models;
using NutriPath.Api.Services.Llm;

namespace NutriPath.Api.Services;

/// <summary>
/// Generates an answer and validates it. When validation rejects it for a fixable reason (a number
/// that isn't in the user's data, the wrong language, an unknown citation, broken JSON), the model
/// is told exactly what was wrong and asked once to rewrite it. Allergy-safety violations are never
/// retried: the user gets the safe fallback and reviewers are told. The rewrite is validated with
/// the same rules, so the guarantee is unchanged; only fewer good answers are thrown away.
/// Shared by the chat, the admin playground and the evaluation CLI.
/// </summary>
public static class GroundedGeneration
{
    public sealed record Outcome(
        LlmResponse Reply, GroundedNutritionAnswer Answer, bool Corrected, string? FirstProblem,
        int TotalTokens, int? InputTokens, int? OutputTokens);

    private static readonly HashSet<string> Correctable =
    [
        GroundedNutritionAnswer.QuantityProblem, GroundedNutritionAnswer.LanguageProblem,
        GroundedNutritionAnswer.CitationProblem, GroundedNutritionAnswer.FormatProblem,
    ];

    /// <param name="ledger">When given, every call is recorded and the rewrite is skipped if the request's limits don't allow it.</param>
    /// <param name="estimate">Counts a request's input tokens before it is sent (for the ledger).</param>
    /// <param name="stage">Ledger label of the first call ("initial" or "failover").</param>
    public static async Task<Outcome> GenerateAsync(ILlmClient client, LlmRequest request, List<KnowledgeChunk> chunks,
        string structuredContext, string language, bool allowCorrection = true, CancellationToken cancellationToken = default,
        Llm.Tokens.TokenLedger? ledger = null, Func<LlmRequest, int>? estimate = null, string stage = "initial")
    {
        var reply = await client.GenerateAsync(request, cancellationToken);
        ledger?.Record(stage, reply, estimate?.Invoke(request) ?? 0);
        var answer = GroundedNutritionAnswer.Parse(reply.Text, chunks, structuredContext, language);
        if (!allowCorrection || answer.Problem is not { } problem || !Correctable.Contains(problem))
            return new(reply, answer, false, answer.Problem, reply.TotalTokens, reply.InputTokens, reply.OutputTokens);

        var rewrite = request with { UserMessage = request.UserMessage + Feedback(answer, language, reply.Text, reply.Truncated) };
        var rewriteInput = estimate?.Invoke(rewrite) ?? 0;
        // A rewrite is one more paid call: only when the request's cumulative limits allow it.
        if (ledger is not null && !ledger.CanAfford(rewriteInput, request.MaxOutputTokens ?? 0, out _))
            return new(reply, answer, false, problem, reply.TotalTokens, reply.InputTokens, reply.OutputTokens);

        LlmResponse second;
        try
        {
            second = await client.GenerateAsync(rewrite, cancellationToken);
            ledger?.Record("correction", second, rewriteInput);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // The correction is best-effort: keep the (safe) fallback from the first attempt.
            return new(reply, answer, false, problem, reply.TotalTokens, reply.InputTokens, reply.OutputTokens);
        }
        var corrected = GroundedNutritionAnswer.Parse(second.Text, chunks, structuredContext, language);
        return new(second, corrected, corrected.Problem is null, problem,
            reply.TotalTokens + second.TotalTokens, Sum(reply.InputTokens, second.InputTokens), Sum(reply.OutputTokens, second.OutputTokens));
    }

    /// <summary>What was wrong, in plain terms the model can act on. Never includes the user's data again.</summary>
    public static string Feedback(GroundedNutritionAnswer rejected, string language, string previousReply, bool truncated = false)
    {
        if (truncated && rejected.Problem == GroundedNutritionAnswer.FormatProblem)
            return "\n\nYOUR PREVIOUS REPLY WAS CUT OFF AT THE OUTPUT LIMIT, so its JSON was incomplete. " +
                   "Reply again with a shorter answer (well under 120 words) as one complete JSON object.";
        var reason = rejected.Problem switch
        {
            GroundedNutritionAnswer.QuantityProblem =>
                $"It contained numbers that are not in the structured data: {string.Join(", ", rejected.UnsupportedQuantities ?? [])}. " +
                "Do not add, subtract, multiply, round or estimate numbers yourself. Quote each number exactly as it appears in the data " +
                "(todaySoFar has the remaining amounts), or describe it without a number.",
            GroundedNutritionAnswer.LanguageProblem =>
                $"It was not written entirely in {Multilingual.Languages.EnglishName(language)} script, or it contained words from another writing system. " +
                "Write the whole answer in the requested language; only food names and units may stay in English.",
            GroundedNutritionAnswer.CitationProblem =>
                "Its sourceIds included an id that is not one of the retrieved documents. Use only the sourceId values given in the reference knowledge, or an empty array.",
            _ => "It was not a valid JSON object with answer, sourceIds and insufficientEvidence, or it contained a URL or link.",
        };
        var excerpt = previousReply.Length > 1500 ? previousReply[..1500] : previousReply;
        return "\n\nYOUR PREVIOUS REPLY WAS REJECTED BY VALIDATION. " + reason +
               "\nRewrite the reply following every rule above. Previous reply (for reference only, do not repeat its mistakes):\n" + excerpt;
    }

    private static int? Sum(int? a, int? b) => a is null && b is null ? null : (a ?? 0) + (b ?? 0);
}
