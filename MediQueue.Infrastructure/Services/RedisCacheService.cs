using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using MediQueue.Application.Interfaces;

namespace MediQueue.Infrastructure.Services;

public class RedisCacheService : ICacheService
{
    /// <summary>
    /// Generation keys live far longer than the maximum data entry TTL (10 minutes)
    /// so any stale data entry expires well before its generation key can expire.
    /// </summary>
    private static readonly TimeSpan GenerationTtl = TimeSpan.FromDays(1);

    /// <summary>Default SCAN page size for prefix scans.</summary>
    internal const int ScanPageSize = 250;

    /// <summary>Maximum keys flushed per delete batch to bound memory and Redis latency.</summary>
    internal const int DeleteBatchSize = 100;

    private readonly IDatabase _db;
    private readonly IConnectionMultiplexer _redis;
    private readonly ILogger<RedisCacheService>? _logger;

    [ActivatorUtilitiesConstructor]
    public RedisCacheService(IConnectionMultiplexer redis, ILogger<RedisCacheService>? logger = null)
    {
        _redis = redis ?? throw new ArgumentNullException(nameof(redis));
        _db = _redis.GetDatabase();
        _logger = logger;
    }

    public async Task SetAsync<T>(string key, T value, TimeSpan expiry)
    {
        if (string.IsNullOrEmpty(key)) return;

        // Serialize outside the transient-error handler so serialization bugs surface immediately.
        var json = JsonSerializer.Serialize(value);

        try
        {
            await _db.StringSetAsync(key, json, expiry);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _logger?.LogWarning(ex, "Redis SetAsync failed transiently for key '{CacheKey}'; continuing without caching.", key);
        }
    }

    public async Task<T?> GetAsync<T>(string key)
    {
        if (string.IsNullOrEmpty(key)) return default;

        RedisValue value;
        try
        {
            value = await _db.StringGetAsync(key);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _logger?.LogWarning(ex, "Redis GetAsync failed transiently for key '{CacheKey}'; treating as cache miss.", key);
            return default;
        }

        if (value.IsNullOrEmpty) return default;

        try
        {
            return JsonSerializer.Deserialize<T>(value!);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            _logger?.LogWarning(
                ex,
                "Redis GetAsync encountered unreadable/incompatible payload for key '{CacheKey}' (target type {TargetType}); evicting entry and treating as cache miss.",
                key,
                typeof(T).Name);

            try
            {
                await _db.KeyDeleteAsync(key);
            }
            catch (Exception deleteEx) when (deleteEx is RedisException or TimeoutException)
            {
                _logger?.LogWarning(deleteEx, "Failed to evict corrupt Redis cache key '{CacheKey}'.", key);
            }

            return default;
        }
    }

    public async Task RemoveAsync(string key)
    {
        if (string.IsNullOrEmpty(key)) return;

        try
        {
            await _db.KeyDeleteAsync(key);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _logger?.LogWarning(ex, "Redis RemoveAsync failed transiently for key '{CacheKey}'.", key);
        }
    }

    public async Task RemoveByPrefixAsync(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return;

        var endpoints = _redis.GetEndPoints();
        if (endpoints.Length == 0) return;

        var pattern = EscapeRedisGlobPrefix(prefix) + "*";

        foreach (var endpoint in endpoints)
        {
            var server = _redis.GetServer(endpoint);
            if (!server.IsConnected || server.IsReplica) continue;

            var isCluster = server.ServerType == ServerType.Cluster;
            var batch = new List<RedisKey>(DeleteBatchSize);

            try
            {
                foreach (var key in server.Keys(database: _db.Database, pattern: pattern, pageSize: ScanPageSize))
                {
                    batch.Add(key);
                    if (batch.Count >= DeleteBatchSize)
                    {
                        await DeleteBatchAsync(batch, isCluster);
                        batch.Clear();
                    }
                }

                if (batch.Count > 0)
                {
                    await DeleteBatchAsync(batch, isCluster);
                }
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                _logger?.LogWarning(
                    ex,
                    "Redis RemoveByPrefixAsync failed on endpoint '{Endpoint}' for prefix '{CachePrefix}'; continuing remaining primary endpoints.",
                    endpoint,
                    prefix);
            }
        }
    }

    private async Task DeleteBatchAsync(List<RedisKey> batch, bool isCluster)
    {
        if (isCluster)
        {
            await DeleteIndividuallyAsync(batch);
            return;
        }

        try
        {
            await _db.KeyDeleteAsync(batch.ToArray());
        }
        catch (RedisServerException ex) when (ex.Message.Contains("CROSSSLOT", StringComparison.OrdinalIgnoreCase))
        {
            // Defensive fallback when cluster topology is behind a proxy or reported as non-cluster.
            _logger?.LogWarning(
                ex,
                "Redis multi-key delete hit CROSSSLOT for batch of {Count} keys; falling back to pipelined per-key delete.",
                batch.Count);
            await DeleteIndividuallyAsync(batch);
        }
    }

    private Task DeleteIndividuallyAsync(List<RedisKey> batch)
        => Task.WhenAll(batch.Select(key => _db.KeyDeleteAsync(key)));

    public async Task<string> GetGenerationAsync(string generationKey)
    {
        if (string.IsNullOrEmpty(generationKey))
            throw new ArgumentException("Generation key cannot be null or empty.", nameof(generationKey));

        var existing = await _db.StringGetAsync(generationKey);
        if (!existing.IsNullOrEmpty)
            return existing.ToString();

        var candidate = Guid.NewGuid().ToString("N");
        var initialized = await _db.StringSetAsync(generationKey, candidate, GenerationTtl, when: When.NotExists);
        if (initialized)
            return candidate;

        var winner = await _db.StringGetAsync(generationKey);
        if (!winner.IsNullOrEmpty)
            return winner.ToString();

        throw new InvalidOperationException($"Could not read or initialize cache generation for '{generationKey}'.");
    }

    public async Task<string> AdvanceGenerationAsync(string generationKey)
    {
        if (string.IsNullOrEmpty(generationKey))
            throw new ArgumentException("Generation key cannot be null or empty.", nameof(generationKey));

        var nextToken = Guid.NewGuid().ToString("N");
        await _db.StringSetAsync(generationKey, nextToken, GenerationTtl);
        return nextToken;
    }

    internal static string EscapeRedisGlobPrefix(string prefix)
    {
        var sb = new StringBuilder(prefix.Length);
        foreach (var ch in prefix)
        {
            if (ch is '\\' or '*' or '?' or '[' or ']')
            {
                sb.Append('\\');
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }
}
