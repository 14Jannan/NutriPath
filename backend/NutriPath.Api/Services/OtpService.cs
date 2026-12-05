using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NutriPath.Api.Data;
using NutriPath.Api.Models;

namespace NutriPath.Api.Services;

public enum OtpIssueOutcome { Issued, CoolingDown, DailyLimitReached }

public enum OtpCheck { Valid, Invalid, Locked }

/// <summary>
/// Issues and checks emailed one-time codes. Codes are stored as an HMAC keyed by a server secret
/// (not reversible from a database copy), expire after 10 minutes, allow 5 wrong guesses, can be
/// re-sent once a minute and at most 10 times a day, and are single-use even under concurrent
/// verification (the challenge row is a concurrency token).
/// </summary>
public sealed class OtpService(NutriPathDbContext db, IOptions<JwtSettings> jwt, TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(60);
    public const int MaxFailedAttempts = 5;
    public const int MaxPerDay = 10;

    private readonly byte[] _key = HKDF.DeriveKey(HashAlgorithmName.SHA256,
        Encoding.UTF8.GetBytes(jwt.Value.Key), 32, info: Encoding.UTF8.GetBytes("nutripath-otp-v1"));

    /// <summary>
    /// Creates a new code (replacing any outstanding one) and returns it for emailing. Nothing is
    /// saved until the caller saves the context, so the code and other changes commit together.
    /// </summary>
    public async Task<(OtpIssueOutcome Outcome, string? Code)> IssueAsync(Guid userId, OtpPurpose purpose, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var recent = await db.OtpChallenges.Where(c => c.UserId == userId && c.Purpose == purpose && c.CreatedAtUtc > now.AddDays(-1))
            .OrderByDescending(c => c.CreatedAtUtc).ToListAsync(ct);
        if (recent.Count > 0 && now - recent[0].CreatedAtUtc < ResendCooldown) return (OtpIssueOutcome.CoolingDown, null);
        if (recent.Count >= MaxPerDay) return (OtpIssueOutcome.DailyLimitReached, null);

        foreach (var open in recent.Where(c => c.ConsumedAtUtc is null))
        {
            open.ConsumedAtUtc = now;
            open.ConsumedReason = "superseded";
        }
        var code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString("D6");
        var challenge = new OtpChallenge { UserId = userId, Purpose = purpose, CreatedAtUtc = now, ExpiresAtUtc = now + Lifetime };
        challenge.CodeHash = Hash(challenge.Id, code);
        db.OtpChallenges.Add(challenge);
        return (OtpIssueOutcome.Issued, code);
    }

    /// <summary>
    /// Checks a code against the newest open challenge. A valid code is consumed in the same save
    /// as the caller's other changes; a wrong one counts an attempt and is saved immediately.
    /// Throws <see cref="DbUpdateConcurrencyException"/> from the caller's save when another
    /// request used or guessed the same challenge at the same moment.
    /// </summary>
    public async Task<OtpCheck> CheckAsync(Guid userId, OtpPurpose purpose, string? code, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var challenge = await db.OtpChallenges
            .Where(c => c.UserId == userId && c.Purpose == purpose && c.ConsumedAtUtc == null && c.ExpiresAtUtc > now)
            .OrderByDescending(c => c.CreatedAtUtc).FirstOrDefaultAsync(ct);
        if (challenge is null) return OtpCheck.Invalid;

        var normalized = (code ?? "").Trim();
        var expected = Convert.FromBase64String(challenge.CodeHash);
        var actual = Convert.FromBase64String(Hash(challenge.Id, normalized));
        if (normalized.Length == 6 && CryptographicOperations.FixedTimeEquals(expected, actual))
        {
            challenge.ConsumedAtUtc = now;
            challenge.ConsumedReason = "used";
            return OtpCheck.Valid;
        }

        challenge.FailedAttempts++;
        var locked = challenge.FailedAttempts >= MaxFailedAttempts;
        if (locked)
        {
            challenge.ConsumedAtUtc = now;
            challenge.ConsumedReason = "locked";
        }
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A parallel guess updated it first; this one still fails.
        }
        return locked ? OtpCheck.Locked : OtpCheck.Invalid;
    }

    private string Hash(Guid challengeId, string code) =>
        Convert.ToBase64String(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{challengeId:N}:{code}")));
}
