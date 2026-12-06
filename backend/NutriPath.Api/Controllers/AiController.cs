using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NutriPath.Api.DTOs;
using NutriPath.Api.Services;

namespace NutriPath.Api.Controllers;

/// <summary>The grounded AI nutrition assistant, and the user's chat history.</summary>
[ApiController]
[Route("api/[controller]")]
[Authorize]
public class AiController : ControllerBase
{
    private readonly IAiService _aiService;
    private readonly IAiUsageService _usage;

    public AiController(IAiService aiService, IAiUsageService usage)
    {
        _aiService = aiService;
        _usage = usage;
    }

    private Guid CurrentUserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    /// <summary>Asks the assistant a question, grounded in the user's real data.</summary>
    /// <remarks>
    /// The backend supplies every number (targets, today's totals, weekly score, database
    /// foods); the AI only explains them. Send <c>localDateTime</c> so the assistant knows the
    /// user's date, day and time, and <c>conversationId</c> to continue a specific conversation
    /// (the recent messages are used as memory). Both the question and answer are saved.
    /// </remarks>
    /// <response code="200">The answer, the knowledge sources used, and the conversation id.</response>
    /// <response code="400">Empty question, or an implausible date/time.</response>
    /// <response code="404">The conversation doesn't exist or isn't the user's.</response>
    /// <response code="429">The user's token allowance is used up; the body says when it resets.</response>
    [HttpPost("chat")]
    [ProducesResponseType<ChatResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Chat([FromBody] ChatRequest request, [FromServices] ChatRequestGate gate,
        [FromServices] Data.NutriPathDbContext db, [FromServices] Microsoft.Extensions.Options.IOptionsSnapshot<Models.AiSettings> ai,
        [FromServices] Services.Admin.PlatformSettingsStore platform, [FromServices] Services.Llm.Tokens.AiQuotaService quota)
    {
        // Emergency stop from the admin portal (Feature flags).
        if (!platform.IsEnabled(Services.Admin.FeatureFlags.Assistant))
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "The assistant is temporarily unavailable. Please try again later." });
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        // Failed requests are counted for the admin dashboard (no question text is stored).
        async Task RecordFailureAsync(Data.NutriPathDbContext context, string outcome, int? status)
        {
            context.ChangeTracker.Clear();
            context.AiRequestMetrics.Add(new Models.Admin.AiRequestMetric
            {
                UserId = CurrentUserId, Provider = ai.Value.Provider, Model = "", Outcome = outcome, HttpStatus = status,
                LatencyMs = (int)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            });
            try { await context.SaveChangesAsync(); } catch (Microsoft.EntityFrameworkCore.DbUpdateException) { }
        }

        if (string.IsNullOrWhiteSpace(request.Question))
            return BadRequest(new { message = "A question is required." });
        if (request.Question.Length > 2000)
            return BadRequest(new { message = "Please keep questions under 2,000 characters." });
        if (!ClientDate.TryResolveClock(request.LocalDate, request.LocalDateTime, out var clock))
            return BadRequest(new { message = "Your device's date or time looks wrong. Please check your clock." });
        var language = request.Language?.Trim().ToLowerInvariant();
        if (language is not (null or "" or "auto") && !Services.Multilingual.Languages.IsSupported(language))
            return BadRequest(new { message = "Supported languages are en, ta, si and auto." });

        var usage = await _usage.GetStatusAsync(CurrentUserId);
        if (usage.Locked)
            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                message = "You've reached your assistant limit for now. It resets soon.",
                usage,
            });

        // One answer at a time per user: a double-tap or retry storm must not
        // spend the provider quota twice.
        using var turn = gate.TryEnter(CurrentUserId);
        if (turn is null)
            return Conflict(new { message = "A reply is already being generated. Please wait for it." });

        // Concurrency, per-minute, daily and spending limits; tokens are reserved while the request runs.
        var (lease, refusal) = await quota.TryAdmitAsync(CurrentUserId, HttpContext.RequestAborted);
        if (refusal is not null) return Refused(refusal);
        using var admitted = lease;

        try
        {
            var response = await _aiService.ChatAsync(CurrentUserId, request.Question, clock, request.ConversationId,
                language, HttpContext.RequestAborted);
            return Ok(response with { Usage = await _usage.GetStatusAsync(CurrentUserId) });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (Services.Llm.LlmProviderNotPermittedException)
        {
            await RecordFailureAsync(db, "NotPermitted", null);
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "The assistant isn't available for your account right now.", code = "provider_not_permitted" });
        }
        catch (Services.Llm.Tokens.TokenBudgetExceededException)
        {
            // Nothing optional was left to remove: ask for a narrower question instead of truncating it.
            await RecordFailureAsync(db, "BudgetExceeded", null);
            return UnprocessableEntity(new
            {
                message = "That question needs more context than I can handle at once. Try asking about one thing at a time.",
                code = "context_too_large",
            });
        }
        catch (Services.Llm.Tokens.ProviderQuotaExceededException)
        {
            await RecordFailureAsync(db, "QuotaExceeded", null);
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "The assistant has reached its usage limit for now. Please try again later.", code = "provider_quota" });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            await RecordFailureAsync(db, ex is Services.Llm.LlmRateLimitedException ? "RateLimited" : "ProviderError",
                ex is HttpRequestException { StatusCode: { } code } ? (int)code : null);
            if (ex is Services.Llm.LlmRateLimitedException { RetryAfter: { } wait } && wait > TimeSpan.Zero)
                Response.Headers.RetryAfter = ((int)Math.Ceiling(Math.Min(wait.TotalSeconds, 3600))).ToString(
                    System.Globalization.CultureInfo.InvariantCulture);
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "The assistant is temporarily unavailable. Please try again." });
        }
    }

    private ObjectResult Refused(Services.Llm.Tokens.QuotaRefusal refusal)
    {
        if (refusal.RetryAfter is { } wait && wait > TimeSpan.Zero)
            Response.Headers.RetryAfter = ((int)Math.Ceiling(Math.Min(wait.TotalSeconds, 86400))).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return StatusCode(refusal.StatusCode, new { message = refusal.Message, code = refusal.Code });
    }

    /// <summary>How much of the user's assistant allowance is used, and when it resets if locked.</summary>
    [HttpGet("usage")]
    [ProducesResponseType<AiUsageStatus>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetUsage() => Ok(await _usage.GetStatusAsync(CurrentUserId));

    /// <summary>Gets the most recent conversation, oldest message first.</summary>
    [HttpGet("history")]
    [ProducesResponseType<List<ChatHistoryMessage>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetHistory() => Ok(await _aiService.GetHistoryAsync(CurrentUserId));

    /// <summary>Lists the user's past conversations, most recently active first.</summary>
    [HttpGet("conversations")]
    [ProducesResponseType<List<ConversationSummary>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListConversations() => Ok(await _aiService.ListConversationsAsync(CurrentUserId));

    /// <summary>Gets every message of one conversation, oldest first.</summary>
    /// <response code="404">The conversation doesn't exist or isn't the user's.</response>
    [HttpGet("conversations/{id:guid}/messages")]
    [ProducesResponseType<List<ChatHistoryMessage>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetConversationMessages(Guid id)
    {
        try
        {
            return Ok(await _aiService.GetConversationMessagesAsync(CurrentUserId, id));
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }

    /// <summary>Searches all of the user's messages (case-insensitive, newest first, up to 30).</summary>
    /// <param name="q">At least 2 characters.</param>
    [HttpGet("search")]
    [ProducesResponseType<List<ChatSearchResult>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Search([FromQuery] string q) =>
        Ok(await _aiService.SearchAsync(CurrentUserId, q ?? string.Empty));

    /// <summary>Rates one of the user's assistant answers; "Unsafe" also opens a safety review.</summary>
    /// <remarks>Sending feedback shares that question and answer with NutriPath's reviewers.</remarks>
    [HttpPost("messages/{id:guid}/feedback")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Feedback(Guid id, [FromBody] Services.Admin.FeedbackRequest request,
        [FromServices] Services.Admin.QualityService quality, [FromServices] Services.Admin.PlatformSettingsStore platform,
        CancellationToken ct)
    {
        if (!platform.IsEnabled(Services.Admin.FeatureFlags.AssistantFeedback))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Feedback is turned off right now." });
        try
        {
            await quality.SubmitAsync(CurrentUserId, id, request, ct);
            return NoContent();
        }
        catch (KeyNotFoundException)
        {
            return NotFound(new { message = "Answer not found." });
        }
        catch (Services.Admin.AdminRuleException ex)
        {
            return StatusCode(ex.Status, new { message = ex.Message });
        }
    }

    /// <summary>Starts a new, empty conversation. Earlier ones stay in the history.</summary>
    [HttpPost("conversations")]
    [ProducesResponseType<NewConversationResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> StartNewConversation() =>
        Ok(new NewConversationResponse(await _aiService.StartNewConversationAsync(CurrentUserId)));

    /// <summary>Permanently deletes one conversation and its messages.</summary>
    /// <response code="404">The conversation doesn't exist or isn't the user's.</response>
    [HttpDelete("conversations/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteConversation(Guid id)
    {
        try
        {
            await _aiService.DeleteConversationAsync(CurrentUserId, id);
            return NoContent();
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }
}
