using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NutriPath.Api.DTOs;
using NutriPath.Api.Services;

namespace NutriPath.Api.Controllers;

/// <summary>
/// The user's own recipes. Nutrition is always calculated by the backend from the ingredients;
/// recipes are private and another user's recipe is reported as not found.
/// </summary>
[ApiController]
[Route("api/recipes")]
[Authorize]
public sealed class RecipesController(RecipeService recipes) : ControllerBase
{
    private Guid CurrentUserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    /// <summary>The user's recipes, most recently edited first; optional name filter.</summary>
    [HttpGet]
    [ProducesResponseType<List<RecipeSummaryDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] string? query) => Ok(await recipes.ListAsync(CurrentUserId, query));

    /// <summary>One recipe with its ingredients and a fresh calculation.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType<RecipeDetailDto>(StatusCodes.Status200OK)]
    public Task<IActionResult> Get(Guid id) => Run(async () => Ok(await recipes.GetAsync(CurrentUserId, id)));

    /// <summary>Calculates a recipe without saving it: the builder's live preview.</summary>
    [HttpPost("analyze")]
    [ProducesResponseType<RecipeAnalysisDto>(StatusCodes.Status200OK)]
    public Task<IActionResult> Analyze([FromBody] RecipeInput input) => Run(async () => Ok(await recipes.PreviewAsync(CurrentUserId, input)));

    /// <summary>Saves a new recipe (version 1).</summary>
    [HttpPost]
    [ProducesResponseType<RecipeDetailDto>(StatusCodes.Status200OK)]
    public Task<IActionResult> Create([FromBody] RecipeInput input) => Run(async () => Ok(await recipes.CreateAsync(CurrentUserId, input)));

    /// <summary>Saves changes as a new version. Meals already logged keep the version they logged.</summary>
    /// <response code="409">The recipe changed since expectedVersion; reload and retry.</response>
    [HttpPut("{id:guid}")]
    [ProducesResponseType<RecipeDetailDto>(StatusCodes.Status200OK)]
    public Task<IActionResult> Update(Guid id, [FromBody] RecipeInput input) => Run(async () => Ok(await recipes.UpdateAsync(CurrentUserId, id, input)));

    /// <summary>Copies a recipe as a new one.</summary>
    [HttpPost("{id:guid}/duplicate")]
    public Task<IActionResult> Duplicate(Guid id) => Run(async () => Ok(await recipes.DuplicateAsync(CurrentUserId, id)));

    /// <summary>Deletes a recipe. Meals that logged it keep their values.</summary>
    [HttpDelete("{id:guid}")]
    public Task<IActionResult> Delete(Guid id) => Run(async () =>
    {
        await recipes.DeleteAsync(CurrentUserId, id);
        return NoContent();
    });

    /// <summary>Saved versions, newest first.</summary>
    [HttpGet("{id:guid}/versions")]
    public Task<IActionResult> Versions(Guid id) => Run(async () => Ok(await recipes.VersionsAsync(CurrentUserId, id)));

    /// <summary>Nutrition for a portion: give servings (e.g. 0.5) or cookedGrams.</summary>
    [HttpGet("{id:guid}/portion")]
    [ProducesResponseType<RecipePortionDto>(StatusCodes.Status200OK)]
    public Task<IActionResult> Portion(Guid id, [FromQuery] decimal? servings, [FromQuery] decimal? cookedGrams) =>
        Run(async () => Ok(await recipes.PortionAsync(CurrentUserId, id, servings, cookedGrams)));

    /// <summary>Logs servings or a cooked weight of the recipe into a meal, with a nutrient snapshot.</summary>
    [HttpPost("{id:guid}/log")]
    [ProducesResponseType<MealItemResponse>(StatusCodes.Status200OK)]
    public Task<IActionResult> Log(Guid id, [FromBody] LogRecipeRequest request) => Run(async () =>
    {
        if (!ClientDate.TryResolve(request.Date, out var date))
            return BadRequest(new { message = ClientDate.InvalidMessage });
        return Ok(await recipes.LogAsync(CurrentUserId, id, request with { Date = date }));
    });

    /// <summary>
    /// Reads a recipe described in the user's own words (English, Tamil, Sinhala or mixed) into a
    /// draft ingredient list with catalogue candidates and any questions to answer. Nothing is
    /// saved and the text isn't stored: the user confirms the draft and saves it with POST /api/recipes,
    /// where the backend calculates the nutrition. Uses the assistant allowance.
    /// </summary>
    /// <response code="429">The user's AI allowance is used up.</response>
    /// <response code="503">AI recipe analysis is switched off or no provider may process this account.</response>
    [HttpPost("extract")]
    [ProducesResponseType<RecipeExtractionResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Extract([FromBody] RecipeExtractionRequest request,
        [FromServices] RecipeExtractionService extraction, [FromServices] IAiUsageService usage,
        [FromServices] ChatRequestGate gate, [FromServices] Services.Admin.PlatformSettingsStore platform,
        [FromServices] Data.NutriPathDbContext db, [FromServices] Microsoft.Extensions.Options.IOptionsSnapshot<Models.AiSettings> ai,
        [FromServices] Services.Llm.Tokens.AiQuotaService quota)
    {
        if (!platform.IsEnabled(Services.Admin.FeatureFlags.Assistant) || !platform.IsEnabled(Services.Admin.FeatureFlags.RecipeAnalysis))
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "AI recipe analysis is switched off right now. You can still build the recipe by hand." });
        var language = request.Language?.Trim().ToLowerInvariant();
        if (language is not (null or "" or "auto") && !Services.Multilingual.Languages.IsSupported(language))
            return BadRequest(new { message = "Supported languages are en, ta, si and auto." });

        var status = await usage.GetStatusAsync(CurrentUserId);
        if (status.Locked)
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "You've reached your AI limit for now. It resets soon.", usage = status });
        using var turn = gate.TryEnter(CurrentUserId);
        if (turn is null) return Conflict(new { message = "Another AI request is still running. Please wait for it." });
        var (lease, refusal) = await quota.TryAdmitAsync(CurrentUserId, HttpContext.RequestAborted);
        if (refusal is not null)
        {
            if (refusal.RetryAfter is { } wait && wait > TimeSpan.Zero)
                Response.Headers.RetryAfter = ((int)Math.Ceiling(Math.Min(wait.TotalSeconds, 86400))).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return StatusCode(refusal.StatusCode, new { message = refusal.Message, code = refusal.Code });
        }
        using var admitted = lease;

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        async Task RecordFailureAsync(string outcome, int? httpStatus)
        {
            db.ChangeTracker.Clear();
            db.AiRequestMetrics.Add(new Models.Admin.AiRequestMetric
            {
                UserId = CurrentUserId, Provider = ai.Value.Provider, Outcome = outcome, HttpStatus = httpStatus,
                Task = Services.Llm.PromptLibrary.Get(Services.Llm.PromptLibrary.RecipeExtraction).Key,
                LatencyMs = (int)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            });
            try { await db.SaveChangesAsync(); } catch (Microsoft.EntityFrameworkCore.DbUpdateException) { }
        }

        try
        {
            return Ok(await extraction.ExtractAsync(CurrentUserId, request with { Language = language is "auto" or "" ? null : language },
                HttpContext.RequestAborted));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (RecipeExtractionFailedException ex)
        {
            return UnprocessableEntity(new { message = ex.Message, code = "extraction_failed" });
        }
        catch (Services.Llm.Tokens.TokenBudgetExceededException)
        {
            await RecordFailureAsync("BudgetExceeded", null);
            return UnprocessableEntity(new
            {
                message = "This recipe is too long to read in one go. Split it into parts, or build it by hand.",
                code = "context_too_large",
            });
        }
        catch (Services.Llm.Tokens.ProviderQuotaExceededException)
        {
            await RecordFailureAsync("QuotaExceeded", null);
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "AI recipe analysis has reached its usage limit for now. You can still build the recipe by hand.", code = "provider_quota" });
        }
        catch (Services.Llm.LlmProviderNotPermittedException)
        {
            await RecordFailureAsync("NotPermitted", null);
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "AI recipe analysis isn't available for your account right now. You can build the recipe by hand.", code = "provider_not_permitted" });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            await RecordFailureAsync(ex is Services.Llm.LlmRateLimitedException ? "RateLimited" : "ProviderError",
                ex is HttpRequestException { StatusCode: { } code } ? (int)code : null);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "AI recipe analysis is temporarily unavailable. Please try again." });
        }
    }

    private async Task<IActionResult> Run(Func<Task<IActionResult>> action)
    {
        try
        {
            return await action();
        }
        catch (KeyNotFoundException)
        {
            return NotFound(new { message = "Recipe not found." });
        }
        catch (RecipeConflictException ex)
        {
            return Conflict(new { message = ex.Message, currentVersion = ex.CurrentVersion });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return UnprocessableEntity(new { message = ex.Message });
        }
    }
}
