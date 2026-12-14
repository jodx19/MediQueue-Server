using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using MediQueue.Application.Interfaces;

namespace MediQueue.Infrastructure.Services;

/// <summary>
/// In-process memory cache fallback for ICacheService.
/// Used automatically by Infrastructure DI when Redis is unavailable.
///
/// Tracks active cache keys with versioned eviction callbacks so
/// <see cref="RemoveByPrefixAsync"/> evicts only matching keys without
/// leaking expired keys or racing with concurrent overwrites.
///
/// Generation tokens use a bounded lifecycle (sliding TTL + strict capacity cap)
/// backed by a per-instance random boot nonce and strictly monotonic sequence
/// counter (<c>{nonce}-{seq:x}</c>). Expiring or evicting a generation entry
/// can therefore never reproduce a prior generation token or reactivate an old
/// cached namespace.
///
/// Cleanup lifecycle: opportunistic (request-driven), not timer- or hosted-service-
/// driven. Expired entries are reclaimed on incoming generation operations once the
/// minimum sweep interval (1 minute by default) elapses, or immediately when capacity
/// is reached. No background threads or disposable timers are allocated.
///
/// Multi-instance note: process-local only; does not synchronize across
/// separate application instances.
/// </summary>
public class MemoryCacheService : ICacheService
{
    /// <summary>
    /// Default idle TTL for tracked generation tokens (3x the 10-minute maximum
    /// consumer data TTL so cached entries expire well before their generation
    /// entry expires during normal operation).
    /// </summary>
    public static readonly TimeSpan DefaultGenerationTtl = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Default strict upper bound on tracked generation entries to prevent unbounded
    /// memory growth under high-cardinality doctor/date probes.
    /// </summary>
    public const int DefaultMaxGenerationEntries = 10_000;

    private readonly IMemoryCache _cache;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _generationTtl;
    private readonly TimeSpan _refreshThreshold;
    private readonly TimeSpan _sweepInterval;
    private readonly int _maxGenerationEntries;
    private readonly string _instanceNonce = Guid.NewGuid().ToString("N")[..12];

    private readonly ConcurrentDictionary<string, long> _keys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, GenerationEntry> _generations = new(StringComparer.Ordinal);
    private readonly object _generationMaintenanceLock = new();
    private long _version;
    private long _generationSequence;
    private long _nextSweepUtcTicks;

    private sealed record GenerationEntry(string Token, DateTimeOffset ExpiresAtUtc, long Sequence);

    [ActivatorUtilitiesConstructor]
    public MemoryCacheService(IMemoryCache cache)
        : this(cache, TimeProvider.System, DefaultGenerationTtl, DefaultMaxGenerationEntries)
    {
    }

    public MemoryCacheService(
        IMemoryCache cache,
        TimeProvider timeProvider,
        TimeSpan generationTtl,
        int maxGenerationEntries)
    {
        if (generationTtl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(generationTtl), "Generation TTL must be positive.");
        if (maxGenerationEntries <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxGenerationEntries), "Max generation entries must be positive.");

        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _generationTtl = generationTtl;
        _refreshThreshold = TimeSpan.FromTicks(Math.Max(1, generationTtl.Ticks / 2));
        _sweepInterval = generationTtl < TimeSpan.FromMinutes(2)
            ? TimeSpan.FromTicks(Math.Max(1, generationTtl.Ticks / 2))
            : TimeSpan.FromMinutes(1);
        _maxGenerationEntries = maxGenerationEntries;
        _nextSweepUtcTicks = (_timeProvider.GetUtcNow() + _sweepInterval).UtcTicks;
    }

    /// <summary>Current number of tracked generation entries (for diagnostics and testing).</summary>
    public int TrackedGenerationCount => _generations.Count;

    public Task SetAsync<T>(string key, T value, TimeSpan expiry)
    {
        if (string.IsNullOrEmpty(key))
            return Task.CompletedTask;

        var entryVersion = Interlocked.Increment(ref _version);
        _keys[key] = entryVersion;

        var options = new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = expiry
        };
        options.RegisterPostEvictionCallback((evictedKey, _, _, state) =>
        {
            if (evictedKey is string k && state is long v)
            {
                _keys.TryRemove(new KeyValuePair<string, long>(k, v));
            }
        }, entryVersion);

        _cache.Set(key, value, options);
        return Task.CompletedTask;
    }

    public Task<T?> GetAsync<T>(string key)
    {
        if (string.IsNullOrEmpty(key))
            return Task.FromResult<T?>(default);

        _cache.TryGetValue(key, out T? value);
        return Task.FromResult(value);
    }

    public Task RemoveAsync(string key)
    {
        if (string.IsNullOrEmpty(key))
            return Task.CompletedTask;

        _keys.TryRemove(key, out _);
        _cache.Remove(key);
        return Task.CompletedTask;
    }

    public Task RemoveByPrefixAsync(string prefix)
    {
        if (string.IsNullOrEmpty(prefix))
            return Task.CompletedTask;

        var matches = new List<KeyValuePair<string, long>>();
        foreach (var entry in _keys)
        {
            if (entry.Key.StartsWith(prefix, StringComparison.Ordinal))
            {
                matches.Add(entry);
            }
        }

        foreach (var match in matches)
        {
            if (_keys.TryRemove(match))
            {
                _cache.Remove(match.Key);
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Process-local bounded generation store. Provides strong intra-process
    /// consistency for single-instance deployments only; does NOT synchronize
    /// across multiple application instances.
    /// </summary>
    public Task<string> GetGenerationAsync(string generationKey)
    {
        if (string.IsNullOrEmpty(generationKey))
            throw new ArgumentException("Generation key cannot be null or empty.", nameof(generationKey));

        var now = _timeProvider.GetUtcNow();
        string resolvedToken;

        while (true)
        {
            if (_generations.TryGetValue(generationKey, out var existing))
            {
                if (existing.ExpiresAtUtc > now)
                {
                    // Throttled sliding TTL refresh using atomic CAS so a concurrent
                    // AdvanceGenerationAsync is never overwritten by a stale refresh.
                    if (existing.ExpiresAtUtc <= now + _refreshThreshold)
                    {
                        var refreshed = existing with { ExpiresAtUtc = now + _generationTtl };
                        _generations.TryUpdate(generationKey, refreshed, existing);
                    }

                    resolvedToken = existing.Token;
                    break;
                }

                // Expired entry -> atomically swap for a strictly new monotonic token.
                var replacement = CreateNextGenerationEntry(now);
                if (_generations.TryUpdate(generationKey, replacement, existing))
                {
                    resolvedToken = replacement.Token;
                    break;
                }

                continue;
            }

            // Absent key -> serialize brand-new insertions under _generationMaintenanceLock
            // so _generations.Count strictly never exceeds _maxGenerationEntries (zero overshoot),
            // while existing-key reads and advances remain completely lock-free.
            lock (_generationMaintenanceLock)
            {
                if (_generations.TryGetValue(generationKey, out var current))
                {
                    if (current.ExpiresAtUtc > now)
                    {
                        if (current.ExpiresAtUtc <= now + _refreshThreshold)
                        {
                            var refreshed = current with { ExpiresAtUtc = now + _generationTtl };
                            _generations.TryUpdate(generationKey, refreshed, current);
                        }

                        resolvedToken = current.Token;
                        break;
                    }

                    var replacement = CreateNextGenerationEntry(now);
                    if (_generations.TryUpdate(generationKey, replacement, current))
                    {
                        resolvedToken = replacement.Token;
                        break;
                    }

                    continue;
                }

                EnsureCapacityForNewEntryLocked(now);
                var created = CreateNextGenerationEntry(now);
                if (_generations.TryAdd(generationKey, created))
                {
                    resolvedToken = created.Token;
                    break;
                }
            }
        }

        TryRunOpportunisticExpiredSweep(now);
        return Task.FromResult(resolvedToken);
    }

    /// <summary>
    /// Advances the process-local generation token for <paramref name="generationKey"/>
    /// to a strictly new, non-repeating monotonic token.
    /// </summary>
    public Task<string> AdvanceGenerationAsync(string generationKey)
    {
        if (string.IsNullOrEmpty(generationKey))
            throw new ArgumentException("Generation key cannot be null or empty.", nameof(generationKey));

        var now = _timeProvider.GetUtcNow();
        string resolvedToken;

        while (true)
        {
            if (_generations.TryGetValue(generationKey, out var existing))
            {
                var next = CreateNextGenerationEntry(now);
                if (_generations.TryUpdate(generationKey, next, existing))
                {
                    resolvedToken = next.Token;
                    break;
                }

                continue;
            }

            lock (_generationMaintenanceLock)
            {
                if (_generations.TryGetValue(generationKey, out var current))
                {
                    var next = CreateNextGenerationEntry(now);
                    if (_generations.TryUpdate(generationKey, next, current))
                    {
                        resolvedToken = next.Token;
                        break;
                    }

                    continue;
                }

                EnsureCapacityForNewEntryLocked(now);
                var created = CreateNextGenerationEntry(now);
                if (_generations.TryAdd(generationKey, created))
                {
                    resolvedToken = created.Token;
                    break;
                }
            }
        }

        TryRunOpportunisticExpiredSweep(now);
        return Task.FromResult(resolvedToken);
    }

    /// <summary>
    /// Test seam invoked immediately before an atomic compare-and-remove attempt
    /// during generation cleanup. No-op in production.
    /// </summary>
    protected virtual void OnBeforeGenerationRemoval(string generationKey)
    {
    }

    private GenerationEntry CreateNextGenerationEntry(DateTimeOffset now)
    {
        var seq = Interlocked.Increment(ref _generationSequence);
        return new GenerationEntry($"{_instanceNonce}-{seq:x}", now + _generationTtl, seq);
    }

    private void TryRunOpportunisticExpiredSweep(DateTimeOffset now)
    {
        if (now.UtcTicks < Volatile.Read(ref _nextSweepUtcTicks))
            return;

        if (!Monitor.TryEnter(_generationMaintenanceLock))
            return;

        try
        {
            // Re-check inside lock so concurrent callers crossing the sweep boundary
            // do not run back-to-back sweeps.
            if (now.UtcTicks < Volatile.Read(ref _nextSweepUtcTicks))
                return;

            SweepExpiredEntriesLocked(now);
        }
        finally
        {
            Monitor.Exit(_generationMaintenanceLock);
        }
    }

    private void SweepExpiredEntriesLocked(DateTimeOffset now)
    {
        // Atomic compare-and-remove ensures a concurrently refreshed or advanced entry
        // is never removed based on a stale snapshot.
        foreach (var kvp in _generations)
        {
            if (kvp.Value.ExpiresAtUtc <= now)
            {
                OnBeforeGenerationRemoval(kvp.Key);
                _generations.TryRemove(kvp);
            }
        }

        Volatile.Write(ref _nextSweepUtcTicks, (now + _sweepInterval).UtcTicks);
    }

    private void EnsureCapacityForNewEntryLocked(DateTimeOffset now)
    {
        if (_generations.Count < _maxGenerationEntries)
            return;

        // First reclaim any expired entries before evicting live entries.
        SweepExpiredEntriesLocked(now);
        if (_generations.Count < _maxGenerationEntries)
            return;

        // Evict the oldest live entry (smallest ExpiresAtUtc, tie-broken by lowest Sequence)
        // via O(N) zero-allocation scan + atomic compare-and-remove. If the selected victim
        // was concurrently refreshed or advanced, TryRemove returns false and the next iteration
        // preserves it and selects the next-oldest entry instead.
        while (_generations.Count >= _maxGenerationEntries)
        {
            var foundVictim = false;
            KeyValuePair<string, GenerationEntry> oldest = default;

            foreach (var kvp in _generations)
            {
                if (!foundVictim || IsOlder(kvp.Value, oldest.Value))
                {
                    oldest = kvp;
                    foundVictim = true;
                }
            }

            if (!foundVictim)
                return;

            OnBeforeGenerationRemoval(oldest.Key);
            _generations.TryRemove(oldest);
        }
    }

    private static bool IsOlder(GenerationEntry candidate, GenerationEntry currentOldest)
    {
        var expiryCompare = candidate.ExpiresAtUtc.CompareTo(currentOldest.ExpiresAtUtc);
        return expiryCompare != 0
            ? expiryCompare < 0
            : candidate.Sequence < currentOldest.Sequence;
    }
}
