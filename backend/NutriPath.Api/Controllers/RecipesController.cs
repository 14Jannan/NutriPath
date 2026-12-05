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
