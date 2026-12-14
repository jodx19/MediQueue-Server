using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Enums;

namespace MediQueue.Application.Common.Caching;

/// <summary>
/// Deterministic, collision-safe, tenant-scoped cache key and generation-token
/// builders for application-layer cached resources.
///
/// Key format invariant:
///   Every data key starts with <c>mq:t:{tenantId:D}:</c> and every generation
///   key starts with <c>mq:gen:t:{tenantId:D}:</c>. A missing (<see cref="Guid.Empty"/>)
///   tenant ID never resolves to a shared key or shared generation.
///
/// Generation-token invariant (four read-through consumers):
///   Each read-through consumer reads the active generation token BEFORE querying
///   the database, embeds that token into the data cache key, and verifies the
///   generation is still active before writing to cache. Mutations advance the
///   generation token atomically so in-flight readers holding an older generation
///   cannot populate the active cache namespace.
///
/// Free-text segments (search terms, MRNs) are normalized (trimmed and lowercased)
/// and encoded with unpadded Base64Url behind a <c>v:</c> tag (or <c>empty</c> when
/// null/whitespace), preventing delimiter (<c>:</c>), sentinel, and Redis glob
/// (<c>*</c>, <c>?</c>, <c>[</c>, <c>]</c>, <c>\</c>) collisions.
/// </summary>
public static class TenantScopedCacheKeys
{
    private const string KeyNamespace = "mq";
    private const string GenerationNamespace = "mq:gen";

    /// <summary>
    /// Resolves the effective tenant ID for cache invalidation: prefers the
    /// persisted entity's <see cref="TenantId"/> (so background jobs without an
    /// HTTP user context still invalidate the owning tenant) and falls back to
    /// the current user's <see cref="TenantId"/> when the entity has not been
    /// stamped yet.
    /// </summary>
    public static Guid ResolveTenantId(Guid entityTenantId, Guid currentUserTenantId)
        => entityTenantId != Guid.Empty ? entityTenantId : currentUserTenantId;

    /// <summary>
    /// Normalizes a free-text token (trim + invariant lowercase) and encodes it
    /// injectively with unpadded Base64Url so arbitrary input characters cannot
    /// collide with key delimiters, sentinel tokens, or Redis glob wildcards.
    /// </summary>
    public static string EncodeNormalizedToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "empty";

        var normalized = value.Trim().ToLowerInvariant();
        var bytes = Encoding.UTF8.GetBytes(normalized);
        var base64Url = Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        return $"v:{base64Url}";
    }

    public static bool IsValidGenerationToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return false;

        foreach (var ch in token)
        {
            var isAllowed = (ch >= '0' && ch <= '9')
                || (ch >= 'a' && ch <= 'z')
                || (ch >= 'A' && ch <= 'Z')
                || ch == '-'
                || ch == '_';
            if (!isAllowed)
                return false;
        }

        return true;
    }

    // ── 1. GetTodaysAppointmentsQuery ────────────────────────────────────────

    public static bool TryTodaysAppointmentsPrefix(Guid tenantId, out string prefix)
    {
        if (tenantId == Guid.Empty)
        {
            prefix = string.Empty;
            return false;
        }

        prefix = $"{KeyNamespace}:t:{tenantId:D}:appointments:today:";
        return true;
    }

    public static bool TryTodaysAppointmentsGenerationKey(Guid tenantId, out string generationKey)
    {
        if (tenantId == Guid.Empty)
        {
            generationKey = string.Empty;
            return false;
        }

        generationKey = $"{GenerationNamespace}:t:{tenantId:D}:appointments:today";
        return true;
    }

    public static bool TryTodaysAppointments(
        Guid tenantId,
        DateTime dateUtc,
        Guid? doctorId,
        string generation,
        out string cacheKey)
    {
        if (!IsValidGenerationToken(generation) || !TryTodaysAppointmentsPrefix(tenantId, out var prefix))
        {
            cacheKey = string.Empty;
            return false;
        }

        var dateSegment = dateUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var doctorSegment = doctorId.HasValue ? doctorId.Value.ToString("D") : "all";
        cacheKey = $"{prefix}g:{generation}:d:{dateSegment}:doc:{doctorSegment}";
        return true;
    }

    // ── 2. GetDoctorsBySpecialtyQuery ────────────────────────────────────────

    public static bool TryDoctorsBySpecialtyPrefix(Guid tenantId, out string prefix)
    {
        if (tenantId == Guid.Empty)
        {
            prefix = string.Empty;
            return false;
        }

        prefix = $"{KeyNamespace}:t:{tenantId:D}:doctors:specialty:";
        return true;
    }

    public static bool TryDoctorsBySpecialtyGenerationKey(Guid tenantId, out string generationKey)
    {
        if (tenantId == Guid.Empty)
        {
            generationKey = string.Empty;
            return false;
        }

        generationKey = $"{GenerationNamespace}:t:{tenantId:D}:doctors:specialty";
        return true;
    }

    public static bool TryDoctorsBySpecialty(
        Guid tenantId,
        MedicalSpecialty specialty,
        int pageNumber,
        int pageSize,
        string generation,
        out string cacheKey)
    {
        if (!IsValidGenerationToken(generation) || !TryDoctorsBySpecialtyPrefix(tenantId, out var prefix))
        {
            cacheKey = string.Empty;
            return false;
        }

        var specialtyValue = ((int)specialty).ToString(CultureInfo.InvariantCulture);
        var page = pageNumber.ToString(CultureInfo.InvariantCulture);
        var size = pageSize.ToString(CultureInfo.InvariantCulture);
        cacheKey = $"{prefix}g:{generation}:s:{specialtyValue}:p:{page}:sz:{size}";
        return true;
    }

    // ── 3. SearchPatientsQuery ───────────────────────────────────────────────

    public static bool TryPatientSearchPrefix(Guid tenantId, out string prefix)
    {
        if (tenantId == Guid.Empty)
        {
            prefix = string.Empty;
            return false;
        }

        prefix = $"{KeyNamespace}:t:{tenantId:D}:patients:search:";
        return true;
    }

    public static bool TryPatientSearchGenerationKey(Guid tenantId, out string generationKey)
    {
        if (tenantId == Guid.Empty)
        {
            generationKey = string.Empty;
            return false;
        }

        generationKey = $"{GenerationNamespace}:t:{tenantId:D}:patients:search";
        return true;
    }

    public static bool TryPatientSearch(
        Guid tenantId,
        string? searchTerm,
        int pageNumber,
        int pageSize,
        string generation,
        out string cacheKey)
    {
        if (!IsValidGenerationToken(generation) || !TryPatientSearchPrefix(tenantId, out var prefix))
        {
            cacheKey = string.Empty;
            return false;
        }

        var encodedTerm = EncodeNormalizedToken(searchTerm);
        var page = pageNumber.ToString(CultureInfo.InvariantCulture);
        var size = pageSize.ToString(CultureInfo.InvariantCulture);
        cacheKey = $"{prefix}g:{generation}:q:{encodedTerm}:p:{page}:sz:{size}";
        return true;
    }

    // ── 4. GetDoctorAvailabilityQuery ────────────────────────────────────────

    public static bool TryDoctorAvailabilityPrefix(Guid tenantId, out string prefix)
    {
        if (tenantId == Guid.Empty)
        {
            prefix = string.Empty;
            return false;
        }

        prefix = $"{KeyNamespace}:t:{tenantId:D}:doctors:availability:";
        return true;
    }

    public static bool TryDoctorAvailabilityPrefix(Guid tenantId, Guid doctorId, out string prefix)
    {
        if (tenantId == Guid.Empty || doctorId == Guid.Empty)
        {
            prefix = string.Empty;
            return false;
        }

        prefix = $"{KeyNamespace}:t:{tenantId:D}:doctors:availability:doc:{doctorId:D}:";
        return true;
    }

    public static bool TryDoctorAvailabilityDoctorGenerationKey(
        Guid tenantId,
        Guid doctorId,
        out string generationKey)
    {
        if (tenantId == Guid.Empty || doctorId == Guid.Empty)
        {
            generationKey = string.Empty;
            return false;
        }

        generationKey = $"{GenerationNamespace}:t:{tenantId:D}:doctors:availability:doc:{doctorId:D}";
        return true;
    }

    public static bool TryDoctorAvailabilityDateGenerationKey(
        Guid tenantId,
        Guid doctorId,
        DateTime date,
        out string generationKey)
    {
        if (tenantId == Guid.Empty || doctorId == Guid.Empty)
        {
            generationKey = string.Empty;
            return false;
        }

        var dateSegment = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        generationKey = $"{GenerationNamespace}:t:{tenantId:D}:doctors:availability:doc:{doctorId:D}:d:{dateSegment}";
        return true;
    }

    public static bool TryDoctorAvailability(
        Guid tenantId,
        Guid doctorId,
        DateTime date,
        string doctorGeneration,
        string dateGeneration,
        out string cacheKey)
    {
        if (!IsValidGenerationToken(doctorGeneration)
            || !IsValidGenerationToken(dateGeneration)
            || !TryDoctorAvailabilityPrefix(tenantId, doctorId, out var prefix))
        {
            cacheKey = string.Empty;
            return false;
        }

        var dateSegment = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        cacheKey = $"{prefix}g:{doctorGeneration}:d:{dateSegment}:dg:{dateGeneration}";
        return true;
    }

    // ── 5. PatientLoginCommand (lockout counter — not a read-through cache) ──

    public static bool TryPatientLoginAttemptsPrefix(Guid tenantId, out string prefix)
    {
        if (tenantId == Guid.Empty)
        {
            prefix = string.Empty;
            return false;
        }

        prefix = $"{KeyNamespace}:t:{tenantId:D}:auth:patient-login-attempts:";
        return true;
    }

    public static bool TryPatientLoginAttempts(Guid tenantId, string? mrn, out string cacheKey)
    {
        if (string.IsNullOrWhiteSpace(mrn) || !TryPatientLoginAttemptsPrefix(tenantId, out var prefix))
        {
            cacheKey = string.Empty;
            return false;
        }

        var encodedMrn = EncodeNormalizedToken(mrn);
        cacheKey = $"{prefix}mrn:{encodedMrn}";
        return true;
    }

    // ── Safe generation read & conditional write helpers ─────────────────────

    /// <summary>
    /// Reads the active generation token for <paramref name="generationKey"/>.
    /// Returns <c>null</c> if the generation store fails or returns an invalid token
    /// so read consumers bypass the cache safely rather than falling back to an
    /// unversioned or shared key.
    /// </summary>
    public static async Task<string?> TryGetActiveGenerationAsync(this ICacheService cache, string generationKey)
    {
        if (string.IsNullOrEmpty(generationKey))
            return null;

        try
        {
            var token = await cache.GetGenerationAsync(generationKey);
            return IsValidGenerationToken(token) ? token : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Writes <paramref name="value"/> only if <paramref name="generationKey"/>
    /// still matches <paramref name="expectedGeneration"/>. Prevents an in-flight
    /// reader holding an obsolete generation from populating the active cache,
    /// and never fails the read query if the cache write throws transiently.
    /// </summary>
    public static async Task SetIfGenerationMatchesAsync<T>(
        this ICacheService cache,
        string generationKey,
        string expectedGeneration,
        string cacheKey,
        T value,
        TimeSpan expiry,
        ILogger? logger = null)
    {
        if (!IsValidGenerationToken(expectedGeneration) || string.IsNullOrEmpty(cacheKey))
            return;

        var currentGeneration = await cache.TryGetActiveGenerationAsync(generationKey);
        if (!string.Equals(currentGeneration, expectedGeneration, StringComparison.Ordinal))
            return;

        try
        {
            await cache.SetAsync(cacheKey, value, expiry);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogCacheWarning(logger, ex, "Best-effort cache population failed for key '{CacheKey}'; returning database result.", cacheKey);
        }
    }

    /// <summary>
    /// Writes <paramref name="value"/> only if BOTH doctor-level and date-level
    /// availability generations still match their expected tokens, and never fails
    /// the read query if the cache write throws transiently.
    /// </summary>
    public static async Task SetIfGenerationsMatchAsync<T>(
        this ICacheService cache,
        string doctorGenerationKey,
        string expectedDoctorGeneration,
        string dateGenerationKey,
        string expectedDateGeneration,
        string cacheKey,
        T value,
        TimeSpan expiry,
        ILogger? logger = null)
    {
        if (!IsValidGenerationToken(expectedDoctorGeneration)
            || !IsValidGenerationToken(expectedDateGeneration)
            || string.IsNullOrEmpty(cacheKey))
            return;

        var currentDoctorGen = await cache.TryGetActiveGenerationAsync(doctorGenerationKey);
        if (!string.Equals(currentDoctorGen, expectedDoctorGeneration, StringComparison.Ordinal))
            return;

        var currentDateGen = await cache.TryGetActiveGenerationAsync(dateGenerationKey);
        if (!string.Equals(currentDateGen, expectedDateGeneration, StringComparison.Ordinal))
            return;

        try
        {
            await cache.SetAsync(cacheKey, value, expiry);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogCacheWarning(logger, ex, "Best-effort cache population failed for key '{CacheKey}'; returning database result.", cacheKey);
        }
    }

    // ── Tenant-scoped post-commit resilient generation-advancing helpers ──────
    // These helpers run AFTER a database commit has already succeeded. If the
    // cache backend fails transiently, the failure is logged as a warning and
    // absorbed so the already-committed business transaction does not surface
    // as a false failure to the caller. Raw ICacheService.AdvanceGenerationAsync
    // remains strict for callers that require explicit failure propagation.

    public static Task InvalidateTodaysAppointmentsAsync(
        this ICacheService cache,
        Guid tenantId,
        ILogger? logger = null)
        => TryTodaysAppointmentsGenerationKey(tenantId, out var genKey)
            ? cache.AdvanceGenerationBestEffortAsync(genKey, logger)
            : Task.CompletedTask;

    public static Task InvalidateDoctorsBySpecialtyAsync(
        this ICacheService cache,
        Guid tenantId,
        ILogger? logger = null)
        => TryDoctorsBySpecialtyGenerationKey(tenantId, out var genKey)
            ? cache.AdvanceGenerationBestEffortAsync(genKey, logger)
            : Task.CompletedTask;

    public static Task InvalidatePatientSearchAsync(
        this ICacheService cache,
        Guid tenantId,
        ILogger? logger = null)
        => TryPatientSearchGenerationKey(tenantId, out var genKey)
            ? cache.AdvanceGenerationBestEffortAsync(genKey, logger)
            : Task.CompletedTask;

    public static Task InvalidateDoctorAvailabilityAsync(
        this ICacheService cache,
        Guid tenantId,
        Guid doctorId,
        DateTime date,
        ILogger? logger = null)
        => TryDoctorAvailabilityDateGenerationKey(tenantId, doctorId, date, out var genKey)
            ? cache.AdvanceGenerationBestEffortAsync(genKey, logger)
            : Task.CompletedTask;

    public static Task InvalidateDoctorAvailabilityForDoctorAsync(
        this ICacheService cache,
        Guid tenantId,
        Guid doctorId,
        ILogger? logger = null)
        => TryDoctorAvailabilityDoctorGenerationKey(tenantId, doctorId, out var genKey)
            ? cache.AdvanceGenerationBestEffortAsync(genKey, logger)
            : Task.CompletedTask;

    public static async Task InvalidateAppointmentCachesAsync(
        this ICacheService cache,
        Guid tenantId,
        Guid doctorId,
        DateTime scheduledAt,
        ILogger? logger = null)
    {
        await cache.InvalidateDoctorAvailabilityAsync(tenantId, doctorId, scheduledAt, logger);
        await cache.InvalidateTodaysAppointmentsAsync(tenantId, logger);
    }

    public static async Task InvalidateRescheduledAppointmentCachesAsync(
        this ICacheService cache,
        Guid tenantId,
        Guid doctorId,
        DateTime oldScheduledAt,
        DateTime newScheduledAt,
        ILogger? logger = null)
    {
        await cache.InvalidateDoctorAvailabilityAsync(tenantId, doctorId, oldScheduledAt, logger);
        if (newScheduledAt.Date != oldScheduledAt.Date)
        {
            await cache.InvalidateDoctorAvailabilityAsync(tenantId, doctorId, newScheduledAt, logger);
        }
        await cache.InvalidateTodaysAppointmentsAsync(tenantId, logger);
    }

    private static async Task AdvanceGenerationBestEffortAsync(
        this ICacheService cache,
        string generationKey,
        ILogger? logger)
    {
        try
        {
            await cache.AdvanceGenerationAsync(generationKey);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogCacheWarning(
                logger,
                ex,
                "Post-commit cache generation invalidation failed for '{GenerationKey}'; database commit remains valid and stale entries will expire by TTL.",
                generationKey);
        }
    }

    private static void LogCacheWarning(ILogger? logger, Exception ex, string messageTemplate, string key)
    {
        if (logger is not null)
        {
            logger.LogWarning(ex, messageTemplate, key);
        }
        else
        {
            Trace.TraceWarning($"[MediQueue.Cache] {messageTemplate.Replace("{GenerationKey}", key).Replace("{CacheKey}", key)} Exception: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
