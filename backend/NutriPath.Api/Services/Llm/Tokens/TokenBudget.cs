using Microsoft.Extensions.Options;

namespace NutriPath.Api.Services.Llm.Tokens;

/// <summary>The AI tasks NutriPath budgets separately. Stored in request metrics, so keep them stable.</summary>
public static class AiTasks
{
    public const string SimpleNutrition = "simple-nutrition";
    public const string PersonalNutrition = "personal-nutrition";
    public const string GeneralRag = "general-rag";
    public const string MealRecommendation = "meal-recommendation";
    public const string RecipeExtraction = "recipe-extraction";
    public const string RecipeAnalysis = "recipe-analysis";
    public const string WeeklySummary = "weekly-summary";
    public const string ToolCalling = "tool-calling";

    /// <summary>
    /// A question the routing rules can't classify (most Tamil and Sinhala questions, whose routing
    /// words have no reviewed lexicon yet): it gets the broad context it always got, within a budget
    /// sized for it, rather than a narrower guess.
    /// </summary>
    public const string BroadContext = "broad-context";

    /// <summary>Answered by the backend without a model call.</summary>
    public const string Direct = "direct";

    public static readonly string[] All =
        [SimpleNutrition, PersonalNutrition, GeneralRag, MealRecommendation, RecipeExtraction, RecipeAnalysis, WeeklySummary, ToolCalling, BroadContext];
}

/// <summary>One task's limits. Totals include the reserved output (and reasoning) tokens.</summary>
public sealed class TaskBudgetSettings
{
    /// <summary>Most tokens (input + reserved output) one model call for this task may plan for.</summary>
    public int TotalTokens { get; set; }
    /// <summary>Output tokens reserved for the reply itself; the model's reasoning reserve is added to it.</summary>
    public int OutputTokens { get; set; }
    /// <summary>Most input tokens spent on earlier conversation turns.</summary>
    public int HistoryTokens { get; set; }
    /// <summary>Most input tokens spent on retrieved knowledge.</summary>
    public int KnowledgeTokens { get; set; }
    /// <summary>Most knowledge chunks, even when more would fit. 0 skips retrieval.</summary>
    public int MaxKnowledgeChunks { get; set; }

    public TaskBudgetSettings Clone() => (TaskBudgetSettings)MemberwiseClone();
}

/// <summary>Limits on read-only tool use within one request.</summary>
public sealed class ToolBudgetSettings
{
    public int MaxCallsPerRequest { get; set; } = 3;
    /// <summary>Planning rounds (model-chosen lookups). One round: tools never call the model again.</summary>
    public int MaxRounds { get; set; } = 1;
    /// <summary>Most tokens one tool result may add; larger results are reduced to their essential fields.</summary>
    public int MaxResultTokens { get; set; } = 600;
    public int CallTimeoutSeconds { get; set; } = 5;
}

/// <summary>Limits on everything one user request may spend, across planning, rewrites, stages and failover.</summary>
public sealed class RequestLimitSettings
{
    public int MaxCumulativeInputTokens { get; set; } = 24_000;
    public int MaxCumulativeOutputTokens { get; set; } = 8_000;
    /// <summary>Most model calls for one user request (first attempt, rewrite, failover, planning, stages).</summary>
    public int MaxModelCalls { get; set; } = 6;
    public int MaxDurationSeconds { get; set; } = 90;
}

/// <summary>
/// Token budgets for every AI task, bound from "AI:TokenBudget". The defaults are starting points
/// sized from the measured prompt sizes (see docs/token-budgets.md), not tuned on live traffic.
/// </summary>
public sealed class TokenBudgetSettings
{
    /// <summary>Most tokens any single model call may plan for, whatever the task or model.</summary>
    public int ApplicationRequestLimit { get; set; } = 12_000;
    /// <summary>Share of the input budget held back for counting error (estimates) and provider framing.</summary>
    public double SafetyMargin { get; set; } = 0.08;
    public int MinimumSafetyTokens { get; set; } = 64;
    /// <summary>Provider framing per message (role markers, separators).</summary>
    public int MessageOverheadTokens { get; set; } = 8;
    /// <summary>Provider framing per request (start/end markers, JSON-mode preamble).</summary>
    public int RequestOverheadTokens { get; set; } = 24;

    public TokenEstimatorSettings Estimator { get; set; } = new();
    public ToolBudgetSettings Tools { get; set; } = new();
    public RequestLimitSettings Request { get; set; } = new();

    /// <summary>Per-task limits; configuration overrides individual values (e.g. AI:TokenBudget:Tasks:general-rag:TotalTokens).</summary>
    public Dictionary<string, TaskBudgetSettings> Tasks { get; set; } = DefaultTasks();

    /// <summary>
    /// Initial per-task limits. The task brief proposed 2,000-8,000 total tokens; the defaults below
    /// keep those proportions but are raised where the measured mandatory content plus a reasoning
    /// model's output reserve would not fit (docs/token-budgets.md lists both).
    /// </summary>
    public static Dictionary<string, TaskBudgetSettings> DefaultTasks() => new(StringComparer.OrdinalIgnoreCase)
    {
        [AiTasks.SimpleNutrition] = new() { TotalTokens = 4_000, OutputTokens = 700, HistoryTokens = 300, KnowledgeTokens = 600, MaxKnowledgeChunks = 2 },
        [AiTasks.PersonalNutrition] = new() { TotalTokens = 5_000, OutputTokens = 800, HistoryTokens = 600, KnowledgeTokens = 450, MaxKnowledgeChunks = 1 },
        [AiTasks.GeneralRag] = new() { TotalTokens = 5_500, OutputTokens = 800, HistoryTokens = 500, KnowledgeTokens = 1_400, MaxKnowledgeChunks = 4 },
        [AiTasks.MealRecommendation] = new() { TotalTokens = 6_500, OutputTokens = 900, HistoryTokens = 600, KnowledgeTokens = 800, MaxKnowledgeChunks = 2 },
        [AiTasks.RecipeExtraction] = new() { TotalTokens = 6_000, OutputTokens = 2_000, HistoryTokens = 0, KnowledgeTokens = 0, MaxKnowledgeChunks = 0 },
        [AiTasks.RecipeAnalysis] = new() { TotalTokens = 8_000, OutputTokens = 900, HistoryTokens = 600, KnowledgeTokens = 600, MaxKnowledgeChunks = 1 },
        [AiTasks.WeeklySummary] = new() { TotalTokens = 6_500, OutputTokens = 1_100, HistoryTokens = 400, KnowledgeTokens = 450, MaxKnowledgeChunks = 1 },
        [AiTasks.ToolCalling] = new() { TotalTokens = 8_000, OutputTokens = 500, HistoryTokens = 0, KnowledgeTokens = 0, MaxKnowledgeChunks = 0 },
        [AiTasks.BroadContext] = new() { TotalTokens = 7_000, OutputTokens = 1_000, HistoryTokens = 600, KnowledgeTokens = 1_000, MaxKnowledgeChunks = 3 },
    };

    public TaskBudgetSettings For(string task)
    {
        if (Tasks.TryGetValue(task, out var configured) && configured.TotalTokens > 0) return configured;
        return DefaultTasks().TryGetValue(task, out var fallback) ? fallback : DefaultTasks()[AiTasks.PersonalNutrition];
    }
}

/// <summary>The planned budget for one model call.</summary>
/// <param name="Effective">min(model context window, application limit, task limit).</param>
/// <param name="OutputReserve">Reply tokens plus the model's reasoning reserve, capped by the model's output limit.</param>
/// <param name="SafetyBuffer">Held back for counting error and provider framing.</param>
/// <param name="InputAvailable">Effective − output reserve − safety buffer − request framing.</param>
public sealed record TokenBudget(
    string Task,
    string Provider,
    string Model,
    int ContextWindow,
    int ApplicationLimit,
    int TaskLimit,
    int Effective,
    int OutputReserve,
    int ReasoningReserve,
    int SafetyBuffer,
    int InputAvailable,
    TokenCountingStrategy Counting,
    TaskBudgetSettings Limits)
{
    /// <summary>Which limit decided <see cref="Effective"/>: "model", "application" or "task".</summary>
    public string LimitedBy => Effective == ContextWindow ? "model" : Effective == ApplicationLimit ? "application" : "task";
}

/// <summary>The request can't be made to fit its budget without dropping something that must be sent.</summary>
public sealed class TokenBudgetExceededException(string task, int required, int available, string reason)
    : Exception($"The {task} request needs {required} input tokens but only {available} are available: {reason}")
{
    public string Task { get; } = task;
    public int Required { get; } = required;
    public int Available { get; } = available;
}

/// <summary>A request's cumulative spending went over the per-request limits.</summary>
public sealed class RequestTokenLimitException(string reason) : Exception(reason);

/// <summary>
/// Calculates budgets for every AI task from the model's capabilities and configuration, so a
/// model switch recalculates every limit without touching a prompt. Stateless and thread-safe.
/// </summary>
public sealed class TokenBudgetManager(IOptionsMonitor<TokenBudgetSettings>? options = null)
{
    private readonly TokenBudgetSettings? _fixed = options is null ? new TokenBudgetSettings() : null;

    public TokenBudgetManager(TokenBudgetSettings settings) : this((IOptionsMonitor<TokenBudgetSettings>?)null) => _fixed = settings;

    public TokenBudgetSettings Settings => _fixed ?? options!.CurrentValue;

    public ITokenCounter CounterFor(ModelCapabilities capabilities) => TokenCounters.For(capabilities, Settings.Estimator);

    public TokenBudget Plan(string task, ModelCapabilities capabilities)
    {
        var settings = Settings;
        var limits = settings.For(task);
        var effective = Math.Min(capabilities.ContextTokens, Math.Min(settings.ApplicationRequestLimit, limits.TotalTokens));
        var output = Math.Min(capabilities.MaxOutputTokens, limits.OutputTokens + capabilities.ReasoningReserveTokens);
        var beforeSafety = Math.Max(0, effective - output - settings.RequestOverheadTokens);
        var safety = Math.Max(settings.MinimumSafetyTokens, (int)Math.Ceiling(beforeSafety * Math.Clamp(settings.SafetyMargin, 0, 0.5)));
        return new TokenBudget(task, capabilities.Provider, capabilities.ModelPrefix, capabilities.ContextTokens,
            settings.ApplicationRequestLimit, limits.TotalTokens, effective, output, Math.Min(output, capabilities.ReasoningReserveTokens),
            safety, Math.Max(0, beforeSafety - safety), capabilities.TokenCounting, limits);
    }

    /// <summary>Tokens the provider will see for a request: every message plus framing.</summary>
    public int CountRequest(LlmRequest request, ITokenCounter counter)
    {
        var settings = Settings;
        var tokens = settings.RequestOverheadTokens + counter.Count(request.SystemPrompt) + counter.Count(request.UserMessage) +
                     request.History.Sum(m => counter.Count(m.Content) + settings.MessageOverheadTokens) +
                     2 * settings.MessageOverheadTokens;
        // A schema sent as a provider parameter (Gemini) is also input.
        if (request.JsonSchema is not null)
            tokens += counter.Count(System.Text.Json.JsonSerializer.Serialize(request.JsonSchema));
        return tokens;
    }

    /// <summary>
    /// Checks the final serialized request against the budget. Throws rather than letting a
    /// provider truncate or reject it.
    /// </summary>
    public int Validate(LlmRequest request, TokenBudget budget, ITokenCounter counter)
    {
        // The request framing is already outside InputAvailable.
        var used = CountRequest(request, counter) - Settings.RequestOverheadTokens;
        if (used > budget.InputAvailable)
            throw new TokenBudgetExceededException(budget.Task, used, budget.InputAvailable, "the final request is over its input budget");
        return used;
    }
}

/// <summary>One model call within a user request.</summary>
public sealed record LedgerEntry(string Stage, string Provider, string Model, int EstimatedInput, int? InputTokens,
    int? OutputTokens, int? ReasoningTokens, int TotalTokens);

/// <summary>
/// Everything one user request spends: the first call, the validation rewrite, failover, tool
/// planning and staged extraction. Enforces the per-request limits before each further call.
/// </summary>
public sealed class TokenLedger(RequestLimitSettings limits)
{
    private readonly List<LedgerEntry> _entries = [];
    public IReadOnlyList<LedgerEntry> Entries => _entries;

    public int TotalTokens => _entries.Sum(e => e.TotalTokens);
    public int InputTokens => _entries.Sum(e => e.InputTokens ?? e.EstimatedInput);
    public int OutputTokens => _entries.Sum(e => e.OutputTokens ?? Math.Max(0, e.TotalTokens - (e.InputTokens ?? e.EstimatedInput)));
    public int? ReasoningTokens => _entries.Any(e => e.ReasoningTokens is not null) ? _entries.Sum(e => e.ReasoningTokens ?? 0) : null;
    public int EstimatedInputTokens => _entries.Sum(e => e.EstimatedInput);

    /// <summary>Tokens spent on anything but the first attempt (rewrites, failover, planning, extra stages).</summary>
    public int ExtraTokens => _entries.Where(e => e.Stage != "initial").Sum(e => e.TotalTokens);

    public void Record(string stage, LlmResponse reply, int estimatedInput) =>
        _entries.Add(new LedgerEntry(stage, reply.Provider, reply.Model, estimatedInput, reply.InputTokens, reply.OutputTokens,
            reply.ReasoningTokens, reply.TotalTokens));

    /// <summary>Whether one more call of this size stays within the request's limits.</summary>
    public bool CanAfford(int estimatedInput, int outputReserve, out string? reason)
    {
        reason = _entries.Count >= limits.MaxModelCalls ? $"at most {limits.MaxModelCalls} model calls per request"
            : InputTokens + estimatedInput > limits.MaxCumulativeInputTokens ? $"at most {limits.MaxCumulativeInputTokens} input tokens per request"
            : OutputTokens + outputReserve > limits.MaxCumulativeOutputTokens ? $"at most {limits.MaxCumulativeOutputTokens} output tokens per request"
            : null;
        return reason is null;
    }

    public void EnsureCanAfford(int estimatedInput, int outputReserve)
    {
        if (!CanAfford(estimatedInput, outputReserve, out var reason)) throw new RequestTokenLimitException(reason!);
    }
}
