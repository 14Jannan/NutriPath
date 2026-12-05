using NutriPath.Api.Models;

namespace NutriPath.Api.Services;

public interface IJwtTokenService
{
    /// <param name="sessionId">The device session the token belongs to; revoking it ends the token too.</param>
    (string token, DateTime expiresAtUtc) CreateAccessToken(User user, Guid? sessionId = null);
    string CreateRefreshToken();
    string HashRefreshToken(string refreshToken);
}