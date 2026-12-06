using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NutriPath.Api.Data;
using NutriPath.Api.DTOs;
using NutriPath.Api.Models;
using NutriPath.Api.Services.Llm;
using NutriPath.Api.Services.Llm.Tokens;
using NutriPath.Api.Services.Multilingual;

namespace NutriPath.Api.Services;

/// <summary>
/// Ties the two kinds of retrieval together:
/// STRUCTURED (AiContextBuilder — exact numbers from EF Core queries, since
/// "this user's calories today" has exactly one right answer) and
/// SEMANTIC (KnowledgeRetrievalService — TF-IDF similarity over curated
/// nutrition knowledge, where relevant text can be phrased many ways).
/// </summary>
public class AiService : IAiService
{
    private readonly IAiContextBuilder _contextBuilder;
    private readonly IKnowledgeRetrievalService _retrieval;
    private readonly ILlmProviderSelector _providers;
    private readonly ILanguageResolver _languages;
    private readonly AiSettings _settings;
    private readonly NutriPathDbContext _db;
    // Chat text is private, so it's encrypted before it reaches the
    // database and decrypted only when shown to its owner or sent to the AI.
    private readonly IMessageProtector _protector;
    private readonly Admin.RuntimeSettingsStore? _runtime;
    private readonly Admin.PlatformSettingsStore? _platform;
    private readonly AiToolbox? _tools;
    private readonly TokenBudgetManager _budgets;
    private readonly ChatContextAssembler _assembler;
    private readonly AiQuotaService? _quota;

    public AiService(
        IAiContextBuilder contextBuilder,
        IKnowledgeRetrievalService retrieval,
        ILlmProviderSelector providers,
        ILanguageResolver languages,
        IOptions<AiSettings> settings,
        NutriPathDbContext db,
        IMessageProtector protector,
        Admin.RuntimeSettingsStore? runtime = null, Admin.PlatformSettingsStore? platform = null, AiToolbox? tools = null,
        TokenBudgetManager? budgets = null, AiQuotaService? quota = null)
    {
        _budgets = budgets ?? new TokenBudgetManager(new TokenBudgetSettings());
        _assembler = new ChatContextAssembler(_budgets);
        _quota = quota;
        _tools = tools;
        _runtime = runtime;
        _platform = platform;
        _contextBuilder = contextBuilder;
        _retrieval = retrieval;
        _providers = providers;
        _languages = languages;
        _settings = settings.Value;
        _db = db;
        _protector = protector;
    }

    /// <summary>Single-provider setup with the existing Groq client (used by tests and tools).</summary>
    public AiService(
        IAiContextBuilder contextBuilder,
        IKnowledgeRetrievalService retrieval,
        IGroqClient groqClient,
        NutriPathDbContext db,
        IMessageProtector protector)
        : this(contextBuilder, retrieval, new FixedLlmProviderSelector(new GroqLlmClient(groqClient, new GroqSettings().Model)),
            new LanguageResolver(), Options.Create(new AiSettings()), db, protector)
    {
    }

    /// <summary>The JSON shape every answer must follow; property names stay English in every language.</summary>
    public static readonly object AnswerSchema = new
    {
        type = "object",
        properties = new
        {
            answer = new { type = "string", description = "The reply shown to the user, in the requested language." },
            sourceIds = new
            {
                type = "array",
                description = "GUIDs of retrieved documents that support the answer.",
                items = new { type = "string" },
            },
            insufficientEvidence = new { type = "boolean" },
        },
        required = new[] { "answer", "sourceIds", "insufficientEvidence" },
    };

    // How many earlier messages are loaded as candidate memory. Which of them are sent, whole or
    // summarised, is decided by the task's token budget (ChatContextAssembler).
    private const int HistoryCandidates = 40;

    public async Task<ChatResponse> ChatAsync(Guid userId, string question, ClientClock clock, Guid? conversationId = null,
        string? language = null, CancellationToken cancellationToken = default)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        // One limit on the whole request: planning, the answer, a rewrite and failover together.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_budgets.Settings.Request.MaxDurationSeconds, 10, 300)));
        var ct = deadline.Token;

        // ---- Language: explicit request > chat selection > detection > saved preference > default ----
        var profile = await _db.UserProfiles.FirstOrDefaultAsync(p => p.UserId == userId, cancellationToken);
        var resolved = _languages.Resolve(question, language, profile?.PreferredLanguage);
        var selected = Languages.NormalizeCode(language);
        if (profile != null && selected != null && profile.PreferredLanguage != selected)
            profile.PreferredLanguage = selected; // saved with the conversation below

        // ---- 0. Which conversation this continues ----
        var conversation = conversationId is { } id
            ? await _db.AiConversations.FirstOrDefaultAsync(c => c.Id == id && c.UserId == userId)
                ?? throw new KeyNotFoundException("Conversation not found.")
            : await _db.AiConversations
                .Where(c => c.UserId == userId)
                .OrderByDescending(c => c.StartedAtUtc)
                .FirstOrDefaultAsync();

        // ---- Exact questions the backend answers itself: no model call, no tokens ----
        if (AiTaskRouter.DirectScope(question, resolved.Code) is { } directScope &&
            AiTaskRouter.DirectAnswer(question, resolved.Code,
                await _contextBuilder.BuildContextAsync(userId, question, clock, directScope)) is { } direct)
            return await SaveDirectAnswerAsync(userId, conversation, question, direct, resolved, started, cancellationToken);

        // ---- Provider: decided before any personal data is gathered for the prompt ----
        var llm = await _providers.SelectAsync(userId, cancellationToken);
        llm = await WithinProviderQuotaAsync(userId, llm, cancellationToken);

        // Earlier turns, oldest first. Only the raw question/answer text is
        // sent — never old context blocks — so stale numbers from earlier
        // turns can't override today's data below.
        var history = conversation == null
            ? new List<HistoryTurn>()
            : (await _db.AiMessages
                    .Where(m => m.ConversationId == conversation.Id)
                    .OrderByDescending(m => m.CreatedAtUtc)
                    .ThenByDescending(m => m.Role)
                    .Take(HistoryCandidates)
                    .Select(m => new { m.Role, m.Content })
                    .ToListAsync())
                .AsEnumerable()
                .Reverse()
                .Select(m => new HistoryTurn(m.Role == AiMessageRole.User ? "user" : "assistant", _protector.Unprotect(m.Content)))
                .ToList();

        var ledger = new TokenLedger(_budgets.Settings.Request);

        // ---- 1. Read-only tools: saved recipes named in the question, with the portion asked about,
        // calculated by the backend; optionally a model-planned lookup (admin setting). Results join the
        // structured data, so the answer validator accepts exactly these numbers and no others.
        var toolCalls = new List<AiToolCall>();
        var planningTokens = 0;
        if (_tools is not null)
        {
            toolCalls.AddRange(await _tools.RouteAsync(userId, question, ct));
            if (toolCalls.Count == 0 && _runtime?.Ai.Doc.ToolPlanningEnabled == true)
            {
                var (planned, tokens) = await _tools.PlanAsync(userId, llm, question, resolved.Code, ct, ledger);
                toolCalls.AddRange(planned);
                planningTokens = tokens;
            }
        }

        // ---- 2. Task routing (rules, no model call): which data, knowledge and rules this question needs ----
        var route = AiTaskRouter.Classify(question, toolCalls.Any(c => c.Origin == "router"));
        if (toolCalls.Count > 0) route = route with { Modules = route.Modules | PromptModules.ToolResults };

        // ---- 3. STRUCTURED retrieval: exact, current facts for this task only ----
        var structuredContextJson = await _contextBuilder.BuildContextAsync(userId, question, clock, route.Scope);

        // ---- 4. SEMANTIC retrieval: a candidate set; what is sent is chosen within the token budget ----
        var retrievalStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var maxChunks = _budgets.Settings.For(route.Task).MaxKnowledgeChunks;
        var candidates = new List<KnowledgeChunk>();
        if (maxChunks > 0)
        {
            await _retrieval.EnsureIndexBuiltAsync();
            candidates = await _retrieval.SearchCandidatesAsync(question, Math.Max(4, maxChunks * 2));
        }
        var retrievalMs = (int)System.Diagnostics.Stopwatch.GetElapsedTime(retrievalStarted).TotalMilliseconds;

        // ---- 5. Fit the request to this model's budget (recalculated for whichever model answers) ----
        AssembledChat AssembleFor(ILlmClient client, out TokenBudget budget, out ITokenCounter counter)
        {
            var capabilities = ModelCapabilityRegistry.For(client);
            budget = _budgets.Plan(route.Task, capabilities);
            counter = _budgets.CounterFor(capabilities);
            return _assembler.Assemble(budget, counter,
                () => AiPrompt.System(resolved.Code, _settings.Multilingual.Enabled, _platform?.Prompt.Doc.Guidance, route.Modules),
                question, resolved.Code, structuredContextJson, candidates, history, toolCalls, AnswerSchema);
        }

        AssembledChat assembled;
        TokenBudget firstBudget;
        ITokenCounter firstCounter;
        try
        {
            assembled = AssembleFor(llm, out firstBudget, out firstCounter);
        }
        catch (TokenBudgetExceededException)
        {
            // A compatible approved model with more room, where the privacy guard allows it.
            var alternative = await _providers.SelectFallbackAsync(userId, llm.Provider, cancellationToken);
            if (alternative is null) throw;
            assembled = AssembleFor(alternative, out firstBudget, out firstCounter);
            llm = alternative;
        }
        var counterForEstimate = firstCounter;
        int Estimate(LlmRequest r) => _budgets.CountRequest(r, counterForEstimate);

        // ---- 6. Call the model, with the conversation so far as memory ----
        // Validated, with one self-correction for fixable problems; if the provider is down or
        // rate limited, retried once on the other provider where the privacy guard allows it.
        GroundedGeneration.Outcome outcome;
        string? failedOverFrom = null;
        try
        {
            outcome = await GroundedGeneration.GenerateAsync(llm, assembled.Request, assembled.Chunks, assembled.StructuredContext,
                resolved.Code, cancellationToken: ct, ledger: ledger, estimate: Estimate);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            var fallback = await _providers.SelectFallbackAsync(userId, llm.Provider, cancellationToken);
            if (fallback is null) throw;
            failedOverFrom = llm.Provider;
            // The other model may count tokens differently: refit for it.
            var refitted = AssembleFor(fallback, out _, out var fallbackCounter);
            if (!ledger.CanAfford(_budgets.CountRequest(refitted.Request, fallbackCounter), refitted.Request.MaxOutputTokens ?? 0, out _)) throw;
            assembled = refitted;
            outcome = await GroundedGeneration.GenerateAsync(fallback, assembled.Request, assembled.Chunks, assembled.StructuredContext,
                resolved.Code, cancellationToken: ct, ledger: ledger, estimate: r => _budgets.CountRequest(r, fallbackCounter), stage: "failover");
        }
        var reply = outcome.Reply;
        var grounded = outcome.Answer;
        var answer = grounded.Answer;

        // ---- 7. Persist the conversation, WITH what was retrieved ----
        if (conversation == null)
        {
            conversation = new AiConversation { UserId = userId };
            _db.AiConversations.Add(conversation);
        }

        var sources = grounded.References.Select(c => c.Title).ToList();

        _db.AiMessages.Add(new AiMessage
        {
            ConversationId = conversation.Id,
            Role = AiMessageRole.User,
            Content = _protector.Protect(question),
        });
        var answerMessage = new AiMessage
        {
            ConversationId = conversation.Id,
            Role = AiMessageRole.Assistant,
            Content = _protector.Protect(answer),
            // Stored so any answer can later be audited against the exact
            // grounding data and knowledge chunks the model was given. It
            // holds the user's health data too, so it's encrypted as well.
            RetrievedContextJson = _protector.Protect(JsonSerializer.Serialize(new
            {
                structuredContext = JsonDocument.Parse(assembled.StructuredContext).RootElement,
                knowledgeChunks = assembled.Chunks.Select(c => c.Id),
                grounded.References,
                grounded.InsufficientEvidence,
                language = resolved.Code,
                languageSource = resolved.Source,
                provider = reply.Provider,
                model = reply.Model,
                failedOverFrom,
                selfCorrected = outcome.Corrected ? outcome.FirstProblem : null,
                tools = toolCalls.Select(c => new { c.Tool, c.Origin, ok = c.Error is null }),
                validationProblem = grounded.Problem,
                task = route.Task,
                route = route.Reason,
                budgetActions = assembled.Actions,
            })),
        };
        _db.AiMessages.Add(answerMessage);
        // The model tried to promise allergy safety; the user got the safe fallback. Reviewers are told.
        if (answer == GroundedNutritionAnswer.UnverifiedAllergySafety(resolved.Code))
            Admin.QualityService.RaiseBlockedAllergyGuarantee(_db, resolved.Code, reply.Provider, reply.Model);

        // Planning tokens are in the ledger when it recorded them; older paths report them separately.
        var totalTokens = ledger.Entries.Count > 0 ? Math.Max(ledger.TotalTokens, outcome.TotalTokens + planningTokens) : outcome.TotalTokens + planningTokens;
        _db.AiUsageRecords.Add(new AiUsageRecord { UserId = userId, Tokens = totalTokens });
        // Operational metadata for the admin portal; no prompt or answer text.
        var breakdown = assembled.Tokens;
        var overflowActions = assembled.Actions.Where(a => a.Contains("to fit the budget") || a.Contains("no evidence fits")).ToList();
        _db.AiRequestMetrics.Add(new Models.Admin.AiRequestMetric
        {
            UserId = userId, Provider = reply.Provider, Model = reply.Model.Length > 60 ? reply.Model[..60] : reply.Model,
            Language = resolved.Code, TotalTokens = totalTokens,
            InputTokens = ledger.Entries.Any(e => e.InputTokens is not null) ? ledger.InputTokens : outcome.InputTokens,
            OutputTokens = ledger.Entries.Any(e => e.OutputTokens is not null) ? ledger.OutputTokens : outcome.OutputTokens,
            LatencyMs = (int)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, RetrievalMs = retrievalMs,
            Outcome = "Success", ValidationPassed = grounded.Answer != GroundedNutritionAnswer.Unverified(resolved.Code) &&
                grounded.Answer != GroundedNutritionAnswer.UnverifiedAllergySafety(resolved.Code),
            Citations = grounded.References.Count, InsufficientEvidence = grounded.InsufficientEvidence,
            ConfigVersion = _runtime?.Ai.Version ?? 0,
            Task = route.Task,
            EstimatedInputTokens = ledger.EstimatedInputTokens,
            TokenCounting = firstCounter.Exact ? "o200k" : "estimate",
            ReasoningTokens = ledger.ReasoningTokens,
            BudgetTokens = firstBudget.Effective, InputBudgetTokens = firstBudget.InputAvailable,
            SystemPromptTokens = breakdown.System, QuestionTokens = breakdown.Question, StructuredTokens = breakdown.Structured,
            KnowledgeTokens = breakdown.Knowledge, HistoryTokens = breakdown.History, ToolTokens = breakdown.ToolResults,
            ExtraTokens = ledger.ExtraTokens, ModelCalls = Math.Max(1, ledger.Entries.Count),
            BudgetOverflow = overflowActions.Count > 0,
            BudgetActions = overflowActions.Count == 0 ? null : Clip(string.Join("; ", overflowActions), 400),
        });

        await _db.SaveChangesAsync(cancellationToken);

        return new ChatResponse(answer, sources, conversation.Id,
            References: grounded.References, InsufficientEvidence: grounded.InsufficientEvidence,
            Language: resolved.Code, LanguageSource: resolved.Source, Provider: reply.Provider, MessageId: answerMessage.Id);
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..(max - 3)] + "...";

    /// <summary>
    /// The chosen provider, or the permitted fallback when NutriPath's own limit for it is used up.
    /// The privacy guard applies to the fallback as always.
    /// </summary>
    private async Task<ILlmClient> WithinProviderQuotaAsync(Guid userId, ILlmClient llm, CancellationToken ct)
    {
        if (_quota is null || await _quota.ProviderWithinQuotaAsync(llm.Provider, ct)) return llm;
        var fallback = await _providers.SelectFallbackAsync(userId, llm.Provider, ct);
        if (fallback is not null && await _quota.ProviderWithinQuotaAsync(fallback.Provider, ct)) return fallback;
        throw new ProviderQuotaExceededException(llm.Provider);
    }

    /// <summary>A backend answer: saved like any other, recorded with zero tokens and no provider.</summary>
    private async Task<ChatResponse> SaveDirectAnswerAsync(Guid userId, AiConversation? conversation, string question, string answer,
        LanguageResolution resolved, long started, CancellationToken ct)
    {
        if (conversation == null)
        {
            conversation = new AiConversation { UserId = userId };
            _db.AiConversations.Add(conversation);
        }
        _db.AiMessages.Add(new AiMessage { ConversationId = conversation.Id, Role = AiMessageRole.User, Content = _protector.Protect(question) });
        var message = new AiMessage
        {
            ConversationId = conversation.Id, Role = AiMessageRole.Assistant, Content = _protector.Protect(answer),
            RetrievedContextJson = _protector.Protect(JsonSerializer.Serialize(new
            {
                task = AiTasks.Direct, References = Array.Empty<KnowledgeSource>(), InsufficientEvidence = false,
                language = resolved.Code, languageSource = resolved.Source, provider = DirectProvider,
            })),
        };
        _db.AiMessages.Add(message);
        _db.AiRequestMetrics.Add(new Models.Admin.AiRequestMetric
        {
            UserId = userId, Provider = DirectProvider, Model = "backend", Language = resolved.Code, Task = AiTasks.Direct,
            LatencyMs = (int)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            Outcome = "Success", ValidationPassed = true, ModelCalls = 0, ConfigVersion = _runtime?.Ai.Version ?? 0,
        });
        await _db.SaveChangesAsync(ct);
        return new ChatResponse(answer, [], conversation.Id, References: [], InsufficientEvidence: false,
            Language: resolved.Code, LanguageSource: resolved.Source, Provider: DirectProvider, MessageId: message.Id);
    }

    /// <summary>Recorded as the "provider" of answers the backend gives without a model.</summary>
    public const string DirectProvider = "NutriPath";

    public async Task<Guid> StartNewConversationAsync(Guid userId)
    {
        // Old conversations are kept and stay browsable in the history.
        var conversation = new AiConversation { UserId = userId };
        _db.AiConversations.Add(conversation);
        await _db.SaveChangesAsync();
        return conversation.Id;
    }

    public async Task<List<ConversationSummary>> ListConversationsAsync(Guid userId)
    {
        var rows = await _db.AiConversations
            .Where(c => c.UserId == userId && c.Messages.Any())
            .Select(c => new
            {
                c.Id,
                c.StartedAtUtc,
                Count = c.Messages.Count,
                Last = c.Messages.Max(m => m.CreatedAtUtc),
                FirstQuestion = c.Messages
                    .Where(m => m.Role == AiMessageRole.User)
                    .OrderBy(m => m.CreatedAtUtc)
                    .Select(m => m.Content)
                    .FirstOrDefault(),
            })
            .OrderByDescending(c => c.Last)
            .ToListAsync();

        return rows
            .Select(r => new ConversationSummary(r.Id, TitleFrom(Decrypt(r.FirstQuestion)), r.StartedAtUtc, r.Last, r.Count))
            .ToList();
    }

    public async Task<List<ChatHistoryMessage>> GetConversationMessagesAsync(Guid userId, Guid conversationId)
    {
        if (!await _db.AiConversations.AnyAsync(c => c.Id == conversationId && c.UserId == userId))
            throw new KeyNotFoundException("Conversation not found.");

        return await ReadMessagesAsync(conversationId);
    }

    public async Task<List<ChatSearchResult>> SearchAsync(Guid userId, string query)
    {
        query = query.Trim();
        if (query.Length < 2) return new List<ChatSearchResult>();

        // Messages are encrypted, so the database can't search their text.
        // Instead only THIS user's messages are loaded and searched after
        // decrypting — fine at one person's chat volume, and nobody else's
        // messages are ever decrypted for them.
        var messages = (await _db.AiMessages
                .Where(m => m.Conversation!.UserId == userId)
                .OrderByDescending(m => m.CreatedAtUtc)
                .Select(m => new { m.Id, m.ConversationId, m.Role, m.Content, m.CreatedAtUtc })
                .ToListAsync())
            .Select(m => new { m.Id, m.ConversationId, m.Role, Text = _protector.Unprotect(m.Content), m.CreatedAtUtc })
            .ToList();

        // Each conversation's title is its earliest question.
        var titles = messages
            .Where(m => m.Role == AiMessageRole.User)
            .GroupBy(m => m.ConversationId)
            .ToDictionary(g => g.Key, g => g.OrderBy(m => m.CreatedAtUtc).First().Text);

        return messages
            .Where(m => m.Text.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(30)
            .Select(m => new ChatSearchResult(
                m.ConversationId, TitleFrom(titles.GetValueOrDefault(m.ConversationId)), m.Id,
                m.Role.ToString(), Snippet(m.Text, query), m.CreatedAtUtc))
            .ToList();
    }

    public async Task DeleteConversationAsync(Guid userId, Guid conversationId)
    {
        var conversation = await _db.AiConversations.FirstOrDefaultAsync(c => c.Id == conversationId && c.UserId == userId)
            ?? throw new KeyNotFoundException("Conversation not found.");
        _db.AiConversations.Remove(conversation); // messages cascade
        await _db.SaveChangesAsync();
    }

    private string? Decrypt(string? stored) => stored == null ? null : _protector.Unprotect(stored);

    // Both messages of a turn get almost the same timestamp, so Role
    // breaks ties to keep each question ahead of its answer.
    private async Task<List<ChatHistoryMessage>> ReadMessagesAsync(Guid conversationId) =>
        (await _db.AiMessages
            .Where(m => m.ConversationId == conversationId)
            .OrderBy(m => m.CreatedAtUtc)
            .ThenBy(m => m.Role)
            .Select(m => new { m.Id, m.Role, m.Content, m.CreatedAtUtc, m.RetrievedContextJson })
            .ToListAsync())
        .Select(m =>
        {
            var evidence = ReadEvidence(m.RetrievedContextJson);
            return new ChatHistoryMessage(m.Id, m.Role.ToString(), _protector.Unprotect(m.Content), m.CreatedAtUtc,
                evidence.References, evidence.InsufficientEvidence);
        })
        .ToList();

    private (List<KnowledgeSource>? References, bool InsufficientEvidence) ReadEvidence(string? encrypted)
    {
        if (encrypted is null) return (null, false);
        try
        {
            using var context = JsonDocument.Parse(_protector.Unprotect(encrypted));
            var root = context.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, false);
            var references = root.TryGetProperty("References", out var list)
                ? list.Deserialize<List<KnowledgeSource>>() : null;
            var insufficient = root.TryGetProperty("InsufficientEvidence", out var flag) && flag.ValueKind == JsonValueKind.True;
            return (references, insufficient);
        }
        catch (Exception ex) when (ex is JsonException or System.Security.Cryptography.CryptographicException)
        {
            return (null, false);
        }
    }

    // A conversation is named after its first question, shortened.
    private static string TitleFrom(string? firstQuestion)
    {
        var text = (firstQuestion ?? "New chat").ReplaceLineEndings(" ").Trim();
        return text.Length <= 60 ? text : text[..57].TrimEnd() + "...";
    }

    // About 120 characters around the first match, so results show context.
    private static string Snippet(string content, string query)
    {
        var text = content.ReplaceLineEndings(" ");
        var index = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (index < 0 || text.Length <= 120) return text.Length <= 120 ? text : text[..117] + "...";
        var start = Math.Max(0, index - 40);
        var length = Math.Min(120, text.Length - start);
        return (start > 0 ? "..." : "") + text.Substring(start, length) + (start + length < text.Length ? "..." : "");
    }

    public async Task<List<ChatHistoryMessage>> GetHistoryAsync(Guid userId)
    {
        // Same "latest conversation" rule ChatAsync appends to, so the
        // history shown is exactly the thread new messages continue.
        var conversationId = await _db.AiConversations
            .Where(c => c.UserId == userId)
            .OrderByDescending(c => c.StartedAtUtc)
            .Select(c => (Guid?)c.Id)
            .FirstOrDefaultAsync();

        if (conversationId == null) return new List<ChatHistoryMessage>();

        return await ReadMessagesAsync(conversationId.Value);
    }
}
