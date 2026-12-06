using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NutriPath.Api.Data;

namespace NutriPath.Api.Services.Llm.Tokens;

/// <summary>
/// Application-level AI limits, bound from "AI:Quotas". These are NutriPath's own limits; they are
/// separate from a model's context window (see <see cref="TokenBudgetSettings"/>) and from the
/// provider's account rate limits (answered with HTTP 429 and retried a bounded number of times).
/// 0 switches a limit off.
/// </summary>
public sealed class AiQuotaSettings
{
    /// <summary>AI requests (chat questions and recipe extractions) per user per minute.</summary>
    public int RequestsPerUserPerMinute { get; set; } = 6;
    /// <summary>Tokens per user in a rolling 24 hours, on top of the existing rolling allowance (AiUsage). 0 = off.</summary>
    public int TokensPerUserPerDay { get; set; }
    /// <summary>Simultaneous AI requests on this API instance.</summary>
    public int MaxConcurrentRequests { get; set; } = 16;
    /// <summary>How long a request may wait for a free slot before it is turned away.</summary>
    public int QueueWaitSeconds { get; set; } = 2;
    /// <summary>
    /// Tokens held for a request while it runs, so parallel requests can't each pass a limit that
    /// only one of them fits. Roughly one chat question (measured median ~2,050-2,270 total tokens).
    /// </summary>
    public int ReservationTokens { get; set; } = 3_000;
    /// <summary>Estimated spend across all users per UTC day / month, from AI:Pricing. 0 = off.</summary>
    public decimal DailySpendLimitUsd { get; set; }
    public decimal MonthlySpendLimitUsd { get; set; }
    /// <summary>Per-provider limits ("Groq", "Gemini"), e.g. to stay inside a free tier's daily quota.</summary>
    public Dictionary<string, ProviderQuotaSettings> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ProviderQuotaSettings
{
    /// <summary>Tokens per UTC day across all users. 0 = off.</summary>
    public int TokensPerDay { get; set; }
    /// <summary>Requests per minute across all users. 0 = off.</summary>
    public int RequestsPerMinute { get; set; }
}

/// <summary>Why a request was turned away, as the API returns it.</summary>
public sealed record QuotaRefusal(int StatusCode, string Code, string Message, TimeSpan? RetryAfter = null);

/// <summary>A provider is over NutriPath's own limit for it.</summary>
public sealed class ProviderQuotaExceededException(string provider)
    : Exception($"{provider} has reached NutriPath's configured usage limit.")
{
    public string Provider { get; } = provider;
}

/// <summary>
/// In-flight AI work on this instance: a slot per request and the tokens reserved per user.
/// Singleton. Reservation and check happen under one per-user lock, so concurrent requests
/// cannot both pass a limit that only one fits.
/// </summary>
public sealed class AiInFlight(IOptionsMonitor<AiQuotaSettings>? options = null)
{
    private readonly ConcurrentDictionary<Guid, (int Requests, int Tokens)> _pending = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _userLocks = new();
    private SemaphoreSlim? _slots;
    private int _slotCount;
    private readonly Lock _gate = new();

    public (int Requests, int Tokens) Pending(Guid userId) => _pending.GetValueOrDefault(userId);

    internal SemaphoreSlim UserLock(Guid userId) => _userLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));

    internal SemaphoreSlim Slots()
    {
        var wanted = Math.Max(1, options?.CurrentValue.MaxConcurrentRequests ?? 16);
        lock (_gate)
        {
            if (_slots is null || _slotCount != wanted)
            {
                // A changed limit applies to new requests; requests holding the old semaphore release it.
                _slots = new SemaphoreSlim(wanted, wanted);
                _slotCount = wanted;
            }
            return _slots;
        }
    }

    internal void Add(Guid userId, int tokens) =>
        _pending.AddOrUpdate(userId, (1, tokens), (_, p) => (p.Requests + 1, p.Tokens + tokens));

    internal void Remove(Guid userId, int tokens)
    {
        while (_pending.TryGetValue(userId, out var p))
        {
            var next = (Math.Max(0, p.Requests - 1), Math.Max(0, p.Tokens - tokens));
            if (next.Item1 == 0 ? _pending.TryRemove(new KeyValuePair<Guid, (int, int)>(userId, p)) : _pending.TryUpdate(userId, next, p))
                return;
        }
    }

    public int AvailableSlots => Slots().CurrentCount;
}

/// <summary>Admission control for AI requests: concurrency, per-user, provider-wide and spending limits.</summary>
public sealed class AiQuotaService(
    NutriPathDbContext db,
    AiInFlight inFlight,
    IOptionsMonitor<AiQuotaSettings> options,
    IConfiguration configuration,
    IAiUsageService usage,
    TimeProvider? clock = null)
{
    private DateTime Now => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    /// <summary>A held admission; dispose when the request has recorded its usage.</summary>
    public sealed class Lease(AiInFlight inFlight, Guid userId, int tokens, SemaphoreSlim slot) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            inFlight.Remove(userId, tokens);
            slot.Release();
        }
    }

    /// <summary>Admits the request and reserves its tokens, or says why not.</summary>
    public async Task<(Lease? Lease, QuotaRefusal? Refusal)> TryAdmitAsync(Guid userId, CancellationToken ct = default)
    {
        var settings = options.CurrentValue;

        if (await SpendRefusalAsync(settings, ct) is { } spend) return (null, spend);

        var slots = inFlight.Slots();
        if (!await slots.WaitAsync(TimeSpan.FromSeconds(Math.Clamp(settings.QueueWaitSeconds, 0, 30)), ct))
            return (null, new QuotaRefusal(503, "ai_busy", "The assistant is busy right now. Please try again in a moment.", TimeSpan.FromSeconds(5)));

        var userLock = inFlight.UserLock(userId);
        await userLock.WaitAsync(ct);
        try
        {
            var refusal = await UserRefusalAsync(userId, settings, ct);
            if (refusal is not null)
            {
                slots.Release();
                return (null, refusal);
            }
            var tokens = Math.Max(0, settings.ReservationTokens);
            inFlight.Add(userId, tokens);
            return (new Lease(inFlight, userId, tokens, slots), null);
        }
        catch
        {
            slots.Release();
            throw;
        }
        finally
        {
            userLock.Release();
        }
    }

    private async Task<QuotaRefusal?> UserRefusalAsync(Guid userId, AiQuotaSettings settings, CancellationToken ct)
    {
        var pending = inFlight.Pending(userId);
        var now = Now;

        if (settings.RequestsPerUserPerMinute > 0)
        {
            var since = now.AddMinutes(-1);
            var recent = await db.AiRequestMetrics.CountAsync(m => m.UserId == userId && m.AtUtc > since, ct) + pending.Requests;
            if (recent >= settings.RequestsPerUserPerMinute)
                return new QuotaRefusal(429, "rate_limited", "You're asking very quickly. Please wait a minute and try again.", TimeSpan.FromSeconds(60));
        }

        // The existing rolling allowance, now counting tokens already reserved by requests in flight.
        var status = await usage.GetStatusAsync(userId);
        if (status.TokensUsed + pending.Tokens >= status.TokenLimit)
            return new QuotaRefusal(429, "allowance_used", "You've reached your assistant limit for now. It resets soon.",
                status.ResetsAtUtc is { } reset ? reset - now : null);

        if (settings.TokensPerUserPerDay > 0)
        {
            var since = now.AddHours(-24);
            var today = await db.AiUsageRecords.Where(r => r.UserId == userId && r.CreatedAtUtc > since).SumAsync(r => (int?)r.Tokens, ct) ?? 0;
            if (today + pending.Tokens >= settings.TokensPerUserPerDay)
                return new QuotaRefusal(429, "daily_limit", "You've reached today's assistant limit. It resets within 24 hours.", TimeSpan.FromHours(1));
        }
        return null;
    }

    private async Task<QuotaRefusal?> SpendRefusalAsync(AiQuotaSettings settings, CancellationToken ct)
    {
        if (settings.DailySpendLimitUsd <= 0 && settings.MonthlySpendLimitUsd <= 0) return null;
        var now = Now;
        var day = now.Date;
        var month = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var costs = (await db.AiRequestMetrics.AsNoTracking().Where(m => m.AtUtc >= month)
                .Select(m => new { m.AtUtc, m.Provider, m.InputTokens, m.OutputTokens, m.TotalTokens }).ToListAsync(ct))
            .Select(r => (r.AtUtc, Cost: EstimatedCost(configuration, r.Provider, r.InputTokens, r.OutputTokens, r.TotalTokens)))
            .ToList();
        if (settings.DailySpendLimitUsd > 0 && costs.Where(c => c.AtUtc >= day).Sum(c => c.Cost) >= settings.DailySpendLimitUsd)
            return new QuotaRefusal(503, "spend_limit", "The assistant has reached today's usage limit. Please try again tomorrow.");
        if (settings.MonthlySpendLimitUsd > 0 && costs.Sum(c => c.Cost) >= settings.MonthlySpendLimitUsd)
            return new QuotaRefusal(503, "spend_limit", "The assistant has reached this month's usage limit.");
        return null;
    }

    /// <summary>Whether NutriPath's own limit for this provider still has room.</summary>
    public async Task<bool> ProviderWithinQuotaAsync(string provider, CancellationToken ct = default)
    {
        if (!options.CurrentValue.Providers.TryGetValue(provider, out var limit)) return true;
        var now = Now;
        if (limit.TokensPerDay > 0)
        {
            var day = now.Date;
            var used = await db.AiRequestMetrics.Where(m => m.Provider == provider && m.AtUtc >= day).SumAsync(m => (int?)m.TotalTokens, ct) ?? 0;
            if (used >= limit.TokensPerDay) return false;
        }
        if (limit.RequestsPerMinute > 0)
        {
            var since = now.AddMinutes(-1);
            if (await db.AiRequestMetrics.CountAsync(m => m.Provider == provider && m.AtUtc > since, ct) >= limit.RequestsPerMinute) return false;
        }
        return true;
    }

    /// <summary>USD estimated from AI:Pricing (per million tokens). Not provider billing.</summary>
    public static decimal EstimatedCost(IConfiguration configuration, string provider, int? input, int? output, int total)
    {
        decimal Price(string part) => configuration.GetValue<decimal>($"AI:Pricing:{provider}:{part}PerMillion");
        return input is null || output is null
            ? total * Price("Input") / 1_000_000m
            : (input.Value * Price("Input") + output.Value * Price("Output")) / 1_000_000m;
    }
}
