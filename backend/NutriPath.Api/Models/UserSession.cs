using System.ComponentModel.DataAnnotations;

namespace NutriPath.Api.Models;

/// <summary>
/// One signed-in device (a refresh-token family). Every refresh rotates the token inside the
/// session; presenting an already-rotated token later is treated as theft and ends the session.
/// </summary>
public class UserSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastUsedAtUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Absolute end of the session; refreshing doesn't extend past it.</summary>
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    /// <summary>logout, replay, password-reset, revoked-by-user, security-stamp, ...</summary>
    [MaxLength(40)] public string? RevokedReason { get; set; }

    [MaxLength(80)] public string? DeviceName { get; set; }
    [MaxLength(200)] public string? UserAgent { get; set; }
    /// <summary>"web" (HttpOnly cookie) or "native" (secure device storage).</summary>
    [MaxLength(10)] public string Client { get; set; } = "native";

    /// <summary>
    /// The account's security stamp when the session began. When the stamp changes (password reset,
    /// suspension, admin revocation) every older session stops refreshing.
    /// </summary>
    [MaxLength(40)] public string SecurityStamp { get; set; } = string.Empty;

    public List<RefreshTokenRecord> Tokens { get; set; } = new();
}

/// <summary>One issued refresh token, stored only as a hash.</summary>
public class RefreshTokenRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }
    public UserSession? Session { get; set; }

    [MaxLength(100)] public string TokenHash { get; set; } = string.Empty;
    public DateTime IssuedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; }
    /// <summary>Set when the token is exchanged. A concurrency token: only one exchange can win.</summary>
    public DateTime? UsedAtUtc { get; set; }
}

public enum OtpPurpose { EmailVerification = 0, PasswordReset = 1 }

/// <summary>
/// A one-time code sent by email. Only an HMAC of the code is stored; it can be tried a limited
/// number of times and used once.
/// </summary>
public class OtpChallenge
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public OtpPurpose Purpose { get; set; }
    [MaxLength(100)] public string CodeHash { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; }
    /// <summary>Wrong guesses so far. A concurrency token, so parallel guesses can't skip the count.</summary>
    public int FailedAttempts { get; set; }
    /// <summary>Set when used, replaced by a newer code, or locked after too many wrong guesses.</summary>
    public DateTime? ConsumedAtUtc { get; set; }
    [MaxLength(20)] public string? ConsumedReason { get; set; }
}
