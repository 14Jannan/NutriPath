using System.Collections.Concurrent;

namespace NutriPath.Api.Services.Llm;

/// <summary>
/// Stops sending requests to a provider that keeps failing. After <see cref="FailureThreshold"/>
/// consecutive failures the provider is skipped for <see cref="OpenFor"/> when a permitted fallback
/// exists; then one request is let through to test it. User-cancelled requests don't count.
/// </summary>
public sealed class ProviderCircuitBreaker(TimeProvider time)
{
    public const int FailureThreshold = 3;
    public static readonly TimeSpan OpenFor = TimeSpan.FromSeconds(60);

    private sealed class State
    {
        public int Failures;
        public DateTimeOffset? OpenedAt;
        public DateTimeOffset? LastFailureAt;
    }

    private readonly ConcurrentDictionary<string, State> _states = new(StringComparer.OrdinalIgnoreCase);

    public ProviderCircuitBreaker() : this(TimeProvider.System) { }

    /// <summary>True while the provider should be avoided.</summary>
    public bool IsOpen(string provider)
    {
        if (!_states.TryGetValue(provider, out var s)) return false;
        lock (s)
            return s.OpenedAt is { } at && time.GetUtcNow() - at < OpenFor;
    }

    public void RecordSuccess(string provider)
    {
        var s = _states.GetOrAdd(provider, _ => new State());
        lock (s)
        {
            s.Failures = 0;
            s.OpenedAt = null;
        }
    }

    public void RecordFailure(string provider)
    {
        var s = _states.GetOrAdd(provider, _ => new State());
        lock (s)
        {
            s.Failures++;
            s.LastFailureAt = time.GetUtcNow();
            // Opens at the threshold, and re-opens when the test request after the pause fails too.
            if (s.Failures >= FailureThreshold) s.OpenedAt = time.GetUtcNow();
        }
    }

    /// <summary>For the admin portal.</summary>
    public IReadOnlyList<object> Snapshot() => _states.Select(kv =>
    {
        lock (kv.Value)
            return (object)new
            {
                provider = kv.Key, consecutiveFailures = kv.Value.Failures, open = IsOpen(kv.Key),
                openedAt = kv.Value.OpenedAt, lastFailureAt = kv.Value.LastFailureAt,
            };
    }).ToList();
}

/// <summary>Reports each call's outcome to the circuit breaker without changing it.</summary>
public sealed class HealthTrackedLlmClient(ILlmClient inner, ProviderCircuitBreaker breaker) : ILlmClient
{
    public string Provider => inner.Provider;
    public string Model => inner.Model;

    public async Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await inner.GenerateAsync(request, cancellationToken);
            breaker.RecordSuccess(inner.Provider);
            return response;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            breaker.RecordFailure(inner.Provider);
            throw;
        }
    }
}
