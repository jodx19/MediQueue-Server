using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using MediQueue.Domain.Entities;
using MediQueue.Domain.Interfaces;
using MediQueue.Infrastructure.Persistence.Context;

namespace MediQueue.Infrastructure.Repositories;

public class TenantRepository : ITenantRepository
{
    private readonly ClinicDbContext _context;

    public TenantRepository(ClinicDbContext context)
        => _context = context;

    public async Task<Tenant?> GetByIdAsync(
        Guid id, CancellationToken ct = default)
        => await _context.Tenants
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, ct);

    public async Task<Tenant?> GetBySubdomainAsync(
        string subdomain, CancellationToken ct = default)
        => await _context.Tenants
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(
                t => t.Subdomain == subdomain.ToLowerInvariant(),
                ct);

    public async Task<bool> SubdomainExistsAsync(
        string subdomain, CancellationToken ct = default)
        => await _context.Tenants
            .IgnoreQueryFilters()
            .AnyAsync(
                t => t.Subdomain == subdomain.ToLowerInvariant(),
                ct);

    public async Task AddAsync(
        Tenant tenant, CancellationToken ct = default)
        => await _context.Tenants.AddAsync(tenant, ct);

    public Task UpdateAsync(
        Tenant tenant, CancellationToken ct = default)
    {
        _context.Tenants.Update(tenant);
        return Task.CompletedTask;
    }

    public async Task<bool> SetActiveStatusAsync(
        Guid id,
        bool isActive,
        DateTime utcNow,
        CancellationToken ct = default)
    {
        if (id == Guid.Empty)
            return false;

        if (_context.Database.IsRelational())
        {
            var updatedRows = await _context.Tenants
                .IgnoreQueryFilters()
                .Where(t => t.Id == id && !t.IsDeleted)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(t => t.IsActive, isActive)
                    .SetProperty(t => t.UpdatedAt, utcNow),
                    ct);

            return updatedRows > 0;
        }

        // EF Core InMemory does not support ExecuteUpdateAsync; update only the
        // two targeted columns on a tracked entity so unrelated fields are never overwritten.
        var tenant = await _context.Tenants
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.Id == id && !t.IsDeleted, ct);

        if (tenant is null)
            return false;

        if (isActive)
            tenant.Activate();
        else
            tenant.Suspend();

        var entry = _context.Entry(tenant);
        entry.Property(t => t.UpdatedAt).CurrentValue = utcNow;
        entry.Property(t => t.IsActive).IsModified = true;
        entry.Property(t => t.UpdatedAt).IsModified = true;

        await _context.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<Tenant>> GetAllAsync(
        CancellationToken ct = default)
        => await _context.Tenants
            .IgnoreQueryFilters()
            // Deterministic order so callers do not depend on physical row order.
            .OrderBy(t => t.CreatedAt)
            .AsNoTracking()
            .ToListAsync(ct);
}
