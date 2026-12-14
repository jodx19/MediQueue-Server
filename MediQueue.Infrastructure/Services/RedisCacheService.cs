using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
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

    private readonly IDatabase _db;
    private readonly IConnectionMultiplexer _redis;

    public RedisCacheService(IConnectionMultiplexer redis)
    {
        _redis = redis;
        _db = _redis.GetDatabase();
    }

    public async Task SetAsync<T>(string key, T value, TimeSpan expiry)
    {
        if (string.IsNullOrEmpty(key)) return;

        var json = JsonSerializer.Serialize(value);
        await _db.StringSetAsync(key, json, expiry);
    }

    public async Task<T?> GetAsync<T>(string key)
    {
        if (string.IsNullOrEmpty(key)) return default;

        var value = await _db.StringGetAsync(key);
        if (value.IsNullOrEmpty) return default;

        return JsonSerializer.Deserialize<T>(value!);
    }

    public async Task RemoveAsync(string key)
    {
        if (string.IsNullOrEmpty(key)) return;

        await _db.KeyDeleteAsync(key);
    }

    public async Task RemoveByPrefixAsync(string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return;

        var endpoints = _redis.GetEndPoints();
        if (endpoints.Length == 0) return;

        var pattern = EscapeRedisGlobPrefix(prefix) + "*";

        foreach (var endpoint in endpoints)
        {
            var server = _redis.GetServer(endpoint);
            if (server.IsReplica) continue;

            var keys = server.Keys(database: _db.Database, pattern: pattern).ToArray();
            if (keys.Length > 0)
            {
                await _db.KeyDeleteAsync(keys);
            }
        }
    }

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
