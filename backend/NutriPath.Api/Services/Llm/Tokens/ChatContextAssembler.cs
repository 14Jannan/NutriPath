using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NutriPath.Api.Models;

namespace NutriPath.Api.Services.Llm.Tokens;

/// <summary>Tokens per part of the final request, as counted before sending.</summary>
public sealed record TokenBreakdown(
    int System, int Question, int Structured, int Knowledge, int History, int ToolResults, int Framing, int Total)
{
    public static readonly TokenBreakdown Empty = new(0, 0, 0, 0, 0, 0, 0, 0);
}

/// <summary>The fitted request and what was done to make it fit.</summary>
public sealed record AssembledChat(
    LlmRequest Request,
    List<KnowledgeChunk> Chunks,
    string StructuredContext,
    TokenBreakdown Tokens,
    IReadOnlyList<string> Actions,
    int HistoryIncluded,
    int HistoryAvailable,
    bool EvidenceDroppedForBudget);

/// <summary>An earlier message, oldest first.</summary>
public sealed record HistoryTurn(string Role, string Text);

/// <summary>
/// Builds a chat request that fits its token budget. Selection is token-aware from the start
/// (history and knowledge get their own task budgets); when the whole request is still too large,
/// optional parts are removed in a fixed order:
/// 1. duplicates (knowledge and history), 2. lower-ranked knowledge, 3. optional structured fields,
/// 4. older history (folded into a summary), 5. the summary, 6. optional tool results,
/// 7. the remaining evidence is cut to its most relevant excerpt (or dropped, so the answer says
/// evidence is insufficient). The system rules, the question, allergies, dietary preferences,
/// today's totals and router tool results are never removed: if those alone don't fit, it throws.
/// </summary>
public sealed partial class ChatContextAssembler(TokenBudgetManager budgets)
{
    /// <summary>Longest single earlier message, in tokens; longer ones are shortened (history is context, not data).</summary>
    public const int MaxTokensPerHistoryMessage = 350;

    // Never removed for tokens.
    private static readonly HashSet<string> MandatoryKeys =
        ["now", "allergies", "dietaryPreferences", "todaySoFar", "dailyTargets", "userGoal"];

    // Optional structured fields, least useful first. Fields the task depends on are kept until last.
    private static readonly string[] OptionalKeyOrder =
        ["relevantFoodsFromDatabase", "loggingStreak", "todaysLog", "mealsLoggedToday", "last7Days", "mealSuggestionCandidates", "weeklyScore"];

    private static readonly Dictionary<string, string[]> TaskEssentialKeys = new()
    {
        [AiTasks.WeeklySummary] = ["weeklyScore", "last7Days"],
        [AiTasks.MealRecommendation] = ["mealSuggestionCandidates", "mealsLoggedToday"],
        [AiTasks.PersonalNutrition] = ["todaysLog"],
    };

    public AssembledChat Assemble(
        TokenBudget budget,
        ITokenCounter counter,
        Func<string> systemPrompt,
        string question,
        string languageCode,
        string structuredContextJson,
        IReadOnlyList<KnowledgeChunk> rankedChunks,
        IReadOnlyList<HistoryTurn> history,
        IReadOnlyList<AiToolCall> toolCalls,
        object? jsonSchema)
    {
        var actions = new List<string>();
        var system = systemPrompt();
        var limits = budget.Limits;

        // ---- Duplicates go first, whatever the budget ----
        var chunks = DeduplicateChunks(rankedChunks, out var duplicateChunks);
        if (duplicateChunks > 0) actions.Add($"removed {duplicateChunks} duplicate knowledge chunk(s)");
        var turns = DeduplicateHistory(history, out var duplicateTurns);
        if (duplicateTurns > 0) actions.Add($"removed {duplicateTurns} repeated earlier message(s)");

        // ---- Knowledge: the best chunks within the task's chunk and token limits ----
        var questionTerms = Terms(question + " " + Multilingual.NutritionTermLexicon.ExpandForKeywordSearch(question,
            Multilingual.LanguageResolver.Detect(question).Language ?? Multilingual.Languages.English));
        var selected = new List<KnowledgeChunk>();
        var knowledgeUsed = 0;
        foreach (var chunk in chunks)
        {
            if (selected.Count >= limits.MaxKnowledgeChunks) break;
            var cost = ChunkTokens(chunk, counter);
            var room = limits.KnowledgeTokens - knowledgeUsed;
            if (cost > room)
            {
                // A long first chunk is cut to its most relevant sentences rather than skipped.
                if (selected.Count == 0 && room > 60 && Excerpt(chunk, questionTerms, room, counter) is { } excerpt)
                {
                    selected.Add(excerpt);
                    knowledgeUsed += ChunkTokens(excerpt, counter);
                    actions.Add("used a relevant excerpt of a long knowledge chunk");
                }
                continue;
            }
            selected.Add(chunk);
            knowledgeUsed += cost;
        }
        var notSelected = chunks.Count - selected.Count;
        if (notSelected > 0 && chunks.Count > 0)
            actions.Add($"left out {notSelected} lower-ranked knowledge chunk(s) (task limit {limits.MaxKnowledgeChunks} / {limits.KnowledgeTokens} tokens)");

        // ---- History: newest turns within the task's history budget; older ones summarised ----
        var (included, summarised) = SelectHistory(turns, limits.HistoryTokens, counter, actions);

        // ---- Structured data and tool results ----
        var context = JsonNode.Parse(structuredContextJson) as JsonObject ?? [];
        var tools = toolCalls.ToList();
        WithTools(context, tools);

        string Summary() => SummaryOf(summarised, question);
        LlmRequest Build() => new(system, AiPrompt.User(context.ToJsonString(), selected, languageCode, question, Summary()),
            included.Select(t => new LlmMessage(t.Role, t.Text)).ToList(), jsonSchema, budget.OutputReserve);
        int Used() => budgets.CountRequest(Build(), counter) - budgets.Settings.RequestOverheadTokens;
        bool Fits() => Used() <= budget.InputAvailable;

        // ---- Overflow: remove optional parts in the fixed order until it fits ----
        while (!Fits() && selected.Count > 1)
        {
            selected.RemoveAt(selected.Count - 1);
            actions.Add("removed a lower-ranked knowledge chunk to fit the budget");
        }

        var essential = TaskEssentialKeys.GetValueOrDefault(budget.Task) ?? [];
        foreach (var key in OptionalKeyOrder.Where(k => !essential.Contains(k)).Concat(essential))
        {
            if (Fits()) break;
            if (MandatoryKeys.Contains(key) || !context.ContainsKey(key)) continue;
            context.Remove(key);
            actions.Add($"removed structured field \"{key}\" to fit the budget");
        }

        while (!Fits() && included.Count > 0)
        {
            // Drop the oldest turn (a whole question-answer pair where possible) into the summary.
            var drop = included.Count >= 2 && included[0].Role == "user" && included[1].Role == "assistant" ? 2 : 1;
            summarised.AddRange(included.Take(drop));
            included.RemoveRange(0, drop);
            actions.Add("moved an older conversation turn into the summary to fit the budget");
        }
        if (!Fits() && summarised.Count > 0)
        {
            summarised.Clear();
            actions.Add("removed the conversation summary to fit the budget");
        }

        while (!Fits() && tools.Any(t => t.Origin != "router"))
        {
            tools.Remove(tools.Last(t => t.Origin != "router"));
            WithTools(context, tools);
            actions.Add("removed an optional tool result to fit the budget");
        }

        var evidenceDropped = false;
        if (!Fits() && selected.Count == 1)
        {
            var overflow = Used() - budget.InputAvailable;
            var room = ChunkTokens(selected[0], counter) - overflow;
            var excerpt = room > 60 ? Excerpt(selected[0], questionTerms, room, counter) : null;
            if (excerpt is not null)
            {
                selected[0] = excerpt;
                actions.Add("cut the remaining evidence to its most relevant excerpt to fit the budget");
            }
            if (!Fits())
            {
                selected.Clear();
                evidenceDropped = true;
                actions.Add("no evidence fits the budget: the answer must say evidence is insufficient");
            }
        }

        var request = Build();
        var used = Used();
        if (used > budget.InputAvailable)
            throw new TokenBudgetExceededException(budget.Task, used, budget.InputAvailable,
                "the rules, the question and the required data alone are larger than the budget");

        var structuredText = context.ToJsonString();
        var historyTokens = request.History.Sum(m => counter.Count(m.Content) + budgets.Settings.MessageOverheadTokens) +
                            counter.Count(Summary());
        var knowledgeTokens = counter.Count(AiPrompt.Knowledge(selected));
        var toolTokens = context["toolResults"] is { } t ? counter.Count(t.ToJsonString()) : 0;
        var structuredTokens = counter.Count(structuredText) - toolTokens;
        var systemTokens = counter.Count(system) + (jsonSchema is null ? 0 : counter.Count(System.Text.Json.JsonSerializer.Serialize(jsonSchema)));
        var questionTokens = counter.Count(question);
        var framing = Math.Max(0, used - systemTokens - questionTokens - structuredTokens - toolTokens - knowledgeTokens - historyTokens);
        return new AssembledChat(request, selected, structuredText,
            new TokenBreakdown(systemTokens, questionTokens, structuredTokens, knowledgeTokens, historyTokens, toolTokens, framing, used),
            actions, included.Count, history.Count, evidenceDropped);
    }

    private static void WithTools(JsonObject context, List<AiToolCall> tools)
    {
        context.Remove("toolResults");
        if (tools.Count == 0) return;
        context["toolResults"] = new JsonArray(tools.Select(c => (JsonNode)new JsonObject
        {
            ["tool"] = c.Tool,
            ["result"] = c.Result?.DeepClone(),
            ["error"] = c.Error,
        }).ToArray());
    }

    private static int ChunkTokens(KnowledgeChunk chunk, ITokenCounter counter) => counter.Count(AiPrompt.Knowledge([chunk]));

    // ---- Duplicates ----

    /// <summary>Removes exact and near-duplicate chunks (same text from two documents, or overlapping chunks), keeping rank order.</summary>
    public static List<KnowledgeChunk> DeduplicateChunks(IReadOnlyList<KnowledgeChunk> chunks, out int removed)
    {
        var kept = new List<(KnowledgeChunk Chunk, HashSet<string> Shingles)>();
        foreach (var chunk in chunks)
        {
            if (kept.Any(k => k.Chunk.Id == chunk.Id)) continue;
            var shingles = Shingles(chunk.Content);
            if (kept.Any(k => Similarity(k.Shingles, shingles) >= 0.8)) continue;
            kept.Add((chunk, shingles));
        }
        removed = chunks.Count - kept.Count;
        return kept.Select(k => k.Chunk).ToList();
    }

    private static HashSet<string> Shingles(string text)
    {
        var words = WordPattern().Matches(text.ToLowerInvariant()).Select(m => m.Value).ToList();
        if (words.Count < 3) return [string.Join(' ', words)];
        return Enumerable.Range(0, words.Count - 2).Select(i => $"{words[i]} {words[i + 1]} {words[i + 2]}").ToHashSet();
    }

    private static double Similarity(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var shared = a.Count(b.Contains);
        return (double)shared / Math.Min(a.Count, b.Count); // containment: a chunk inside a larger one counts as a duplicate
    }

    /// <summary>Drops an earlier question asked again later (and its answer), keeping the latest.</summary>
    public static List<HistoryTurn> DeduplicateHistory(IReadOnlyList<HistoryTurn> history, out int removed)
    {
        var seen = new HashSet<string>();
        var keep = new bool[history.Count];
        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (history[i].Role != "user") { keep[i] = true; continue; }
            var key = string.Join(' ', WordPattern().Matches(history[i].Text.ToLowerInvariant()).Select(m => m.Value));
            keep[i] = key.Length == 0 || seen.Add(key);
            if (!keep[i] && i + 1 < history.Count && history[i + 1].Role == "assistant") keep[i + 1] = false;
        }
        var result = history.Where((_, i) => keep[i]).ToList();
        removed = history.Count - result.Count;
        return result;
    }

    // ---- History ----

    private (List<HistoryTurn> Included, List<HistoryTurn> Summarised) SelectHistory(
        List<HistoryTurn> turns, int budget, ITokenCounter counter, List<string> actions)
    {
        var included = new List<HistoryTurn>();
        var used = 0;
        var shortened = 0;
        for (var i = turns.Count - 1; i >= 0; i--)
        {
            var turn = turns[i];
            var text = Shorten(turn.Text, MaxTokensPerHistoryMessage, counter, out var cut);
            var cost = counter.Count(text) + budgets.Settings.MessageOverheadTokens;
            if (used + cost > budget) break;
            if (cut) shortened++;
            included.Insert(0, turn with { Text = text });
            used += cost;
        }
        // A conversation passed to the model starts with the user's turn.
        while (included.Count > 0 && included[0].Role != "user") included.RemoveAt(0);
        var summarised = turns.Take(turns.Count - included.Count).ToList();
        if (shortened > 0) actions.Add($"shortened {shortened} long earlier message(s)");
        if (summarised.Count > 0) actions.Add($"summarised {summarised.Count} older message(s) instead of sending them");
        return (included, summarised);
    }

    /// <summary>
    /// A short, deterministic summary of older turns: the user's earlier questions, most relevant to
    /// the current question first. No model call, no numbers from old answers (they may be stale).
    /// </summary>
    public static string SummaryOf(IReadOnlyList<HistoryTurn> older, string currentQuestion)
    {
        var questions = older.Where(t => t.Role == "user").Select(t => t.Text.ReplaceLineEndings(" ").Trim()).Where(t => t.Length > 0).ToList();
        if (questions.Count == 0) return "";
        var terms = Terms(currentQuestion);
        var picked = questions
            .Select((q, i) => (Question: q, Index: i, Score: Terms(q).Count(terms.Contains)))
            .OrderByDescending(x => x.Score).ThenByDescending(x => x.Index)
            .Take(3).OrderBy(x => x.Index)
            .Select(x => "\"" + (x.Question.Length > 100 ? x.Question[..97].TrimEnd() + "..." : x.Question) + "\"");
        var more = questions.Count > 3 ? $" ({questions.Count - 3} more earlier question(s) not shown.)" : "";
        return $"The user earlier asked: {string.Join("; ", picked)}.{more}";
    }

    private static string Shorten(string text, int maxTokens, ITokenCounter counter, out bool cut)
    {
        cut = false;
        if (counter.Count(text) <= maxTokens) return text;
        cut = true;
        // Proportional first cut, then trim until it fits.
        var length = Math.Max(1, text.Length * maxTokens / Math.Max(1, counter.Count(text)));
        var shortened = text[..Math.Min(text.Length, length)];
        while (shortened.Length > 1 && counter.Count(shortened + " …") > maxTokens) shortened = shortened[..(shortened.Length * 9 / 10)];
        return shortened.TrimEnd() + " …";
    }

    // ---- Evidence excerpts ----

    /// <summary>
    /// The sentences of a chunk most related to the question, in their original order, within
    /// <paramref name="maxTokens"/>. Keeps the chunk's id, document and title, so the citation still
    /// points at the source. Null when not even one sentence fits.
    /// </summary>
    public static KnowledgeChunk? Excerpt(KnowledgeChunk chunk, HashSet<string> questionTerms, int maxTokens, ITokenCounter counter)
    {
        var sentences = SentencePattern().Split(chunk.Content).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        var ranked = sentences.Select((s, i) => (Sentence: s, Index: i, Score: Terms(s).Count(questionTerms.Contains)))
            .OrderByDescending(x => x.Score).ThenBy(x => x.Index).ToList();
        var chosen = new List<(string Sentence, int Index)>();
        foreach (var candidate in ranked)
        {
            var trial = chosen.Append((candidate.Sentence, candidate.Index)).OrderBy(x => x.Index).ToList();
            var copy = Copy(chunk, Join(trial));
            if (counter.Count(AiPrompt.Knowledge([copy])) > maxTokens) continue;
            chosen = trial;
        }
        return chosen.Count == 0 ? null : Copy(chunk, Join(chosen));

        static string Join(List<(string Sentence, int Index)> parts)
        {
            var text = new System.Text.StringBuilder();
            for (var i = 0; i < parts.Count; i++)
            {
                if (i > 0) text.Append(parts[i].Index == parts[i - 1].Index + 1 ? " " : " … ");
                text.Append(parts[i].Sentence);
            }
            return text.ToString();
        }
    }

    private static KnowledgeChunk Copy(KnowledgeChunk chunk, string content) => new()
    {
        Id = chunk.Id, DocumentId = chunk.DocumentId, Category = chunk.Category, Title = chunk.Title, Content = content, Document = chunk.Document,
    };

    public static HashSet<string> Terms(string text) =>
        WordPattern().Matches(text.ToLowerInvariant()).Select(m => m.Value).Where(w => w.Length >= 4 || !IsAsciiWord(w)).ToHashSet();

    private static bool IsAsciiWord(string word) => word.All(c => c < 128);

    [GeneratedRegex(@"[\p{L}\p{M}\p{Nd}]+")]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"(?<=[.!?])\s+|\n+")]
    private static partial Regex SentencePattern();
}
