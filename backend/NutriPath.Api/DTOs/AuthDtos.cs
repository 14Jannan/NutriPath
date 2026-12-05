namespace NutriPath.Api.DTOs;

public record RegisterRequest(string FullName, string Email, string Password);
public record VerifyOtpRequest(string Email, string Code);
public record LoginRequest(string Email, string Password);
public record RefreshRequest(string RefreshToken);
public record SessionRequest(string? RefreshToken);
public record ForgotPasswordRequest(string Email);
public record ResendVerificationRequest(string Email);
public record ResetPasswordRequest(string Email, string Code, string NewPassword);

public record AuthResponse(
    string AccessToken,
    string RefreshToken,
    DateTime AccessTokenExpiresAtUtc,
    Guid UserId,
    string Email,
    string FullName,
    // True for administrator accounts: the mobile app shows the "Administrator Access"
    // screen instead of the nutrition features. Grants no admin privileges.
    bool IsAdmin = false,
    // The device session this sign-in belongs to (listed and revocable in account settings).
    Guid? SessionId = null);

/// <summary>Who is signing in, for the device list. Never used for authorization.</summary>
public record ClientInfo(string? DeviceName, string? UserAgent, bool Web);

/// <summary>A signed-in device shown in account settings.</summary>
public record SessionInfo(Guid Id, string DeviceName, string Client, DateTime CreatedAtUtc, DateTime LastUsedAtUtc, bool IsCurrent);
