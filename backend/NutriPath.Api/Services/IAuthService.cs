using NutriPath.Api.DTOs;

namespace NutriPath.Api.Services;

public interface IAuthService
{
    Task RegisterAsync(RegisterRequest request);
    /// <summary>Re-sends the verification code (silently does nothing during the cooldown or for unknown accounts).</summary>
    Task ResendVerificationAsync(string email);
    Task VerifyOtpAsync(VerifyOtpRequest request);
    Task<AuthResponse> LoginAsync(LoginRequest request, ClientInfo? client = null);
    Task<AuthResponse> RefreshAsync(RefreshRequest request, ClientInfo? client = null);
    Task LogoutAsync(string refreshToken);
    Task ForgotPasswordAsync(ForgotPasswordRequest request);
    Task ResetPasswordAsync(ResetPasswordRequest request);
    Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(Guid userId, Guid? currentSessionId);
    Task<bool> RevokeSessionAsync(Guid userId, Guid sessionId);
    Task<int> RevokeOtherSessionsAsync(Guid userId, Guid? currentSessionId);
}
