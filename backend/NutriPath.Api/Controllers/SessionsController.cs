using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NutriPath.Api.DTOs;
using NutriPath.Api.Services;

namespace NutriPath.Api.Controllers;

/// <summary>The user's signed-in devices: list them and sign any of them out.</summary>
[ApiController]
[Route("api/account/sessions")]
[Authorize]
public sealed class SessionsController(IAuthService auth) : ControllerBase
{
    private Guid CurrentUserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private Guid? CurrentSessionId => Guid.TryParse(User.FindFirstValue(JwtTokenService.SessionClaim), out var id) ? id : null;

    /// <summary>Active device sessions, most recently used first; the current one is marked.</summary>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<SessionInfo>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List() => Ok(await auth.ListSessionsAsync(CurrentUserId, CurrentSessionId));

    /// <summary>Signs one device out. Its refresh token stops working at once and its access token within seconds.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Revoke(Guid id) =>
        await auth.RevokeSessionAsync(CurrentUserId, id) ? NoContent() : NotFound();

    /// <summary>Signs every other device out, keeping this one.</summary>
    [HttpPost("revoke-others")]
    public async Task<IActionResult> RevokeOthers() => Ok(new { revoked = await auth.RevokeOtherSessionsAsync(CurrentUserId, CurrentSessionId) });
}
