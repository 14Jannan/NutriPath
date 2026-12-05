using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NutriPath.Api.Services;
using NutriPath.Api.Services.Ocr;

namespace NutriPath.Api.Controllers;

public sealed record LabelTextRequest(string Text);

/// <summary>A reading of a nutrition label for the user to check; nothing is saved.</summary>
/// <param name="OcrProvider">The text-recognition provider used, or null when the text was pasted.</param>
public sealed record LabelScanResponse(LabelReading Reading, string? OcrProvider, string? RecognisedText);

/// <summary>
/// Nutrition-label reading. The parser is deterministic and always available for text the user
/// pastes (for example copied with the phone's own text recognition). Photo scanning needs a
/// configured OCR provider. Either way the result only pre-fills the "add your own food" form:
/// the user checks the values and saves them through POST /api/foods.
/// </summary>
[ApiController]
[Route("api/foods/label")]
[Authorize]
public sealed class NutritionLabelsController(OcrProviderResolver ocr) : ControllerBase
{
    public const int MaxImageBytes = 5 * 1024 * 1024;

    /// <summary>Whether photos can be read (an OCR provider is configured). Pasting text always works.</summary>
    [HttpGet("status")]
    public IActionResult Status() => Ok(new { imageScanAvailable = ocr.Active is not null, provider = ocr.Active?.Name });

    /// <summary>Reads label text the user pasted or typed.</summary>
    [HttpPost("parse")]
    [ProducesResponseType<LabelScanResponse>(StatusCodes.Status200OK)]
    public IActionResult Parse([FromBody] LabelTextRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Text)) return BadRequest(new { message = "Paste the label text first." });
        if (request.Text.Length > NutritionLabelParser.MaxTextLength)
            return BadRequest(new { message = "That's too much text for one label." });
        return Ok(new LabelScanResponse(NutritionLabelParser.Parse(request.Text), null, null));
    }

    /// <summary>Reads a photo of a label (JPEG or PNG, up to 5 MB). The photo is not stored.</summary>
    /// <response code="503">No text-recognition provider is configured, or it failed.</response>
    [HttpPost("scan")]
    [RequestSizeLimit(MaxImageBytes + 64 * 1024)]
    [ProducesResponseType<LabelScanResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Scan(IFormFile? image, [FromServices] ChatRequestGate gate, CancellationToken ct)
    {
        var provider = ocr.Active;
        if (provider is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "Photo scanning isn't set up. Paste the label text or type the values instead.", code = "ocr_unavailable" });
        if (image is null || image.Length == 0) return BadRequest(new { message = "Attach a photo of the label." });
        if (image.Length > MaxImageBytes) return BadRequest(new { message = "The photo is too large (max 5 MB)." });

        using var buffer = new MemoryStream();
        await image.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        var type = SniffImageType(bytes);
        if (type is null) return BadRequest(new { message = "The photo must be a JPEG or PNG." });

        // One external request at a time per user.
        using var turn = gate.TryEnter(Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value));
        if (turn is null) return Conflict(new { message = "Another request is still running. Please wait for it." });
        string text;
        try
        {
            text = await provider.ReadTextAsync(bytes, type, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "The label couldn't be read right now. Paste the text or type the values instead." });
        }
        if (string.IsNullOrWhiteSpace(text))
            return UnprocessableEntity(new { message = "No text was found. Try a sharper, closer photo of the nutrition table." });
        var recognised = text.Length > NutritionLabelParser.MaxTextLength ? text[..NutritionLabelParser.MaxTextLength] : text;
        return Ok(new LabelScanResponse(NutritionLabelParser.Parse(recognised), provider.Name, recognised));
    }

    /// <summary>The image type from its first bytes, not from what the client claims.</summary>
    public static string? SniffImageType(byte[] bytes) => bytes switch
    {
        [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
        [0x89, 0x50, 0x4E, 0x47, ..] => "image/png",
        _ => null,
    };
}
