using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NutriPath.Api.Data;
using NutriPath.Api.DTOs;
using NutriPath.Api.Models;

namespace NutriPath.Api.Services;

public class AuthService : IAuthService
{
    /// <summary>A rotated token presented again within this window is a benign race (two tabs, a retry), not theft.</summary>
    public static readonly TimeSpan ReuseGrace = TimeSpan.FromSeconds(30);
    /// <summary>A device session ends this long after sign-in, however often it refreshes.</summary>
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(90);
    private const string InvalidCode = "Invalid or expired code.";

    private readonly NutriPathDbContext _db;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IJwtTokenService _jwtTokenService;
    private readonly IEmailService _emailService;
    private readonly ILogger<AuthService> _logger;
    private readonly JwtSettings _jwtSettings;
    private readonly OtpService _otp;
    private readonly Admin.SecurityState? _securityState;

    public AuthService(
        NutriPathDbContext db,
        IPasswordHasher passwordHasher,
        IJwtTokenService jwtTokenService,
        IEmailService emailService,
        ILogger<AuthService> logger,
        IOptions<JwtSettings> jwtSettings,
        OtpService otp,
        Admin.SecurityState? securityState = null)
    {
        _db = db;
        _passwordHasher = passwordHasher;
        _jwtTokenService = jwtTokenService;
        _emailService = emailService;
        _logger = logger;
        _jwtSettings = jwtSettings.Value;
        _otp = otp;
        _securityState = securityState;
    }

    public async Task RegisterAsync(RegisterRequest request)
    {
        var emailExists = await _db.Users.AnyAsync(u => u.Email == request.Email);
        if (emailExists)
            throw new InvalidOperationException("An account with this email already exists.");

        var user = new User
        {
            Email = request.Email,
            PasswordHash = _passwordHasher.Hash(request.Password),
        };

        // A UserProfile is created now with just the name captured at signup.
        user.Profile = new UserProfile { UserId = user.Id, FullName = request.FullName };
        _db.Users.Add(user);

        var (_, code) = await _otp.IssueAsync(user.Id, OtpPurpose.EmailVerification);
        await _db.SaveChangesAsync();

        _logger.LogInformation("Sending verification email.");
        await _emailService.SendAsync(
            request.Email,
            "Verify your NutriPath account",
            $"Your verification code is: {code}\n\nThis code expires in 10 minutes.");
    }

    public async Task ResendVerificationAsync(string email)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == email);
        // Same silent result for unknown, already-verified and cooling-down accounts.
        if (user is null || user.EmailVerified) return;
        var (outcome, code) = await _otp.IssueAsync(user.Id, OtpPurpose.EmailVerification);
        if (outcome != OtpIssueOutcome.Issued) return;
        await _db.SaveChangesAsync();
        await _emailService.SendAsync(user.Email, "Verify your NutriPath account",
            $"Your verification code is: {code}\n\nThis code expires in 10 minutes.");
    }

    public async Task VerifyOtpAsync(VerifyOtpRequest request)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == request.Email)
            ?? throw new InvalidOperationException(InvalidCode);
        if (user.EmailVerified) return;

        var check = await _otp.CheckAsync(user.Id, OtpPurpose.EmailVerification, request.Code);
        ThrowUnlessValid(check);

        user.EmailVerified = true;
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request used the same code at the same moment.
            throw new InvalidOperationException(InvalidCode);
        }
    }

    public async Task<AuthResponse> LoginAsync(LoginRequest request, ClientInfo? client = null)
    {
        var user = await _db.Users.Include(u => u.Profile)
            .FirstOrDefaultAsync(u => u.Email == request.Email)
            ?? throw new UnauthorizedAccessException("Invalid email or password.");

        if (!_passwordHasher.Verify(request.Password, user.PasswordHash))
            throw new UnauthorizedAccessException("Invalid email or password.");

        if (!user.EmailVerified)
            throw new UnauthorizedAccessException("Please verify your email before logging in.");

        if (user.IsSuspended)
            throw new UnauthorizedAccessException("This account is suspended. Please contact NutriPath support.");

        user.LastLoginAtUtc = DateTime.UtcNow;
        var session = StartSession(user, client);
        return await IssueTokensAsync(user, session);
    }

    public async Task<AuthResponse> RefreshAsync(RefreshRequest request, ClientInfo? client = null)
    {
        var hash = _jwtTokenService.HashRefreshToken(request.RefreshToken);
        var now = DateTime.UtcNow;
        var record = await _db.RefreshTokens.Include(t => t.Session).FirstOrDefaultAsync(t => t.TokenHash == hash);
        if (record is null)
            return await RefreshLegacyAsync(hash, client);

        var session = record.Session!;
        if (session.RevokedAtUtc is not null)
            throw new UnauthorizedAccessException("Invalid refresh token.");

        if (record.UsedAtUtc is { } usedAt)
        {
            if (now - usedAt > ReuseGrace)
            {
                // A token that was exchanged long ago is being presented again: someone else has a
                // copy. End the whole session (token family) so neither copy keeps working.
                _logger.LogWarning("Refresh token replay detected; session {SessionId} revoked.", session.Id);
                await RevokeAsync(session, "replay");
            }
            throw new UnauthorizedAccessException("Invalid refresh token.");
        }

        if (record.ExpiresAtUtc <= now || session.ExpiresAtUtc <= now)
            throw new UnauthorizedAccessException("Refresh token expired. Please log in again.");

        var user = await _db.Users.Include(u => u.Profile).SingleAsync(u => u.Id == session.UserId);
        if (user.IsSuspended)
            throw new UnauthorizedAccessException("This account is suspended. Please contact NutriPath support.");
        if (user.SecurityStamp != session.SecurityStamp)
        {
            await RevokeAsync(session, "security-stamp");
            throw new UnauthorizedAccessException("Your session has ended. Please log in again.");
        }

        // Rotation: the presented token is spent and a new one issued in the same session. The
        // UsedAtUtc concurrency token means only one of two simultaneous refreshes can succeed.
        record.UsedAtUtc = now;
        session.LastUsedAtUtc = now;
        try
        {
            return await IssueTokensAsync(user, session);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new UnauthorizedAccessException("Invalid refresh token.");
        }
    }

    /// <summary>
    /// A refresh token issued before device sessions existed (stored on the user row). It is
    /// exchanged once for a device session, so nobody is signed out by the upgrade.
    /// </summary>
    private async Task<AuthResponse> RefreshLegacyAsync(string hash, ClientInfo? client)
    {
        var user = await _db.Users.Include(u => u.Profile).FirstOrDefaultAsync(u => u.RefreshTokenHash == hash)
            ?? throw new UnauthorizedAccessException("Invalid refresh token.");

        if (user.RefreshTokenExpiresAtUtc is not { } expiresAt || expiresAt <= DateTime.UtcNow)
            throw new UnauthorizedAccessException("Refresh token expired. Please log in again.");

        if (user.IsSuspended)
            throw new UnauthorizedAccessException("This account is suspended. Please contact NutriPath support.");

        user.RefreshTokenHash = null;
        user.RefreshTokenExpiresAtUtc = null;
        var session = StartSession(user, client);
        try
        {
            return await IssueTokensAsync(user, session);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new UnauthorizedAccessException("Invalid refresh token.");
        }
    }

    public async Task LogoutAsync(string refreshToken)
    {
        var hash = _jwtTokenService.HashRefreshToken(refreshToken);
        var record = await _db.RefreshTokens.Include(t => t.Session).FirstOrDefaultAsync(t => t.TokenHash == hash);
        if (record?.Session is { RevokedAtUtc: null } session)
        {
            await RevokeAsync(session, "logout");
            return;
        }

        var user = await _db.Users.FirstOrDefaultAsync(u => u.RefreshTokenHash == hash);
        if (user is null) return;
        user.RefreshTokenHash = null;
        user.RefreshTokenExpiresAtUtc = null;
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            // The presented token was already removed or replaced.
        }
    }

    public async Task ForgotPasswordAsync(ForgotPasswordRequest request)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == request.Email);
        if (user == null) return; // Don't reveal whether an email exists.

        // Cooldown and daily limits are silent too: the response never reveals the account.
        var (outcome, code) = await _otp.IssueAsync(user.Id, OtpPurpose.PasswordReset);
        if (outcome != OtpIssueOutcome.Issued) return;
        await _db.SaveChangesAsync();

        await _emailService.SendAsync(
            request.Email,
            "Reset your NutriPath password",
            $"Your password reset code is: {code}\n\nThis code expires in 10 minutes.");
    }

    public async Task ResetPasswordAsync(ResetPasswordRequest request)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == request.Email)
            ?? throw new InvalidOperationException(InvalidCode);

        ThrowUnlessValid(await _otp.CheckAsync(user.Id, OtpPurpose.PasswordReset, request.Code));

        user.PasswordHash = _passwordHasher.Hash(request.NewPassword);

        // Sign out everywhere: a reset is often prompted by a compromised account. The new stamp
        // ends existing access tokens; every device session is revoked in the same save as the
        // code is consumed and the password changed.
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        user.RefreshTokenHash = null;
        user.RefreshTokenExpiresAtUtc = null;
        var sessions = await _db.UserSessions.Where(s => s.UserId == user.Id && s.RevokedAtUtc == null).ToListAsync();
        foreach (var session in sessions)
        {
            session.RevokedAtUtc = DateTime.UtcNow;
            session.RevokedReason = "password-reset";
        }

        await _db.SaveChangesAsync();
        _securityState?.Invalidate(user.Id);
        foreach (var session in sessions) _securityState?.InvalidateUserSession(session.Id);
    }

    public async Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(Guid userId, Guid? currentSessionId)
    {
        var now = DateTime.UtcNow;
        var stamp = await _db.Users.Where(u => u.Id == userId).Select(u => u.SecurityStamp).SingleAsync();
        return await _db.UserSessions
            .Where(s => s.UserId == userId && s.RevokedAtUtc == null && s.ExpiresAtUtc > now && s.SecurityStamp == stamp)
            .OrderByDescending(s => s.LastUsedAtUtc)
            .Select(s => new SessionInfo(s.Id, s.DeviceName ?? "Unnamed device", s.Client, s.CreatedAtUtc, s.LastUsedAtUtc,
                s.Id == currentSessionId))
            .ToListAsync();
    }

    public async Task<bool> RevokeSessionAsync(Guid userId, Guid sessionId)
    {
        var session = await _db.UserSessions.FirstOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId && s.RevokedAtUtc == null);
        if (session is null) return false;
        await RevokeAsync(session, "revoked-by-user");
        return true;
    }

    public async Task<int> RevokeOtherSessionsAsync(Guid userId, Guid? currentSessionId)
    {
        var sessions = await _db.UserSessions
            .Where(s => s.UserId == userId && s.RevokedAtUtc == null && s.Id != currentSessionId).ToListAsync();
        foreach (var session in sessions)
        {
            session.RevokedAtUtc = DateTime.UtcNow;
            session.RevokedReason = "revoked-by-user";
        }
        await _db.SaveChangesAsync();
        foreach (var session in sessions) _securityState?.InvalidateUserSession(session.Id);
        return sessions.Count;
    }

    private UserSession StartSession(User user, ClientInfo? client)
    {
        var session = new UserSession
        {
            UserId = user.Id,
            ExpiresAtUtc = DateTime.UtcNow + SessionLifetime,
            DeviceName = Clean(client?.DeviceName, 80),
            UserAgent = Clean(client?.UserAgent, 200),
            Client = client?.Web == true ? "web" : "native",
            SecurityStamp = user.SecurityStamp,
        };
        _db.UserSessions.Add(session);
        return session;
    }

    private async Task RevokeAsync(UserSession session, string reason)
    {
        session.RevokedAtUtc = DateTime.UtcNow;
        session.RevokedReason = reason;
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            // Already changed by a parallel request; the caller refuses the token either way.
        }
        _securityState?.InvalidateUserSession(session.Id);
    }

    private async Task<AuthResponse> IssueTokensAsync(User user, UserSession session)
    {
        var (accessToken, expiresAtUtc) = _jwtTokenService.CreateAccessToken(user, session.Id);
        var refreshToken = _jwtTokenService.CreateRefreshToken();
        var tokenExpiry = DateTime.UtcNow.AddDays(_jwtSettings.RefreshTokenDays);
        _db.RefreshTokens.Add(new RefreshTokenRecord
        {
            SessionId = session.Id,
            TokenHash = _jwtTokenService.HashRefreshToken(refreshToken),
            ExpiresAtUtc = tokenExpiry < session.ExpiresAtUtc ? tokenExpiry : session.ExpiresAtUtc,
        });
        await _db.SaveChangesAsync();

        var isAdmin = await _db.UserRoles.AnyAsync(r => r.UserId == user.Id);
        return new AuthResponse(
            accessToken,
            refreshToken,
            expiresAtUtc,
            user.Id,
            user.Email,
            user.Profile?.FullName ?? string.Empty,
            isAdmin,
            session.Id);
    }

    private static void ThrowUnlessValid(OtpCheck check)
    {
        if (check == OtpCheck.Locked)
            throw new InvalidOperationException("Too many incorrect attempts. Request a new code.");
        if (check != OtpCheck.Valid)
            throw new InvalidOperationException(InvalidCode);
    }

    private static string? Clean(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return text.Length == 0 ? null : text.Length <= max ? text : text[..max];
    }
}
