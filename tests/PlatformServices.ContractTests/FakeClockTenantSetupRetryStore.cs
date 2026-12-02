using System.Collections.Concurrent;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantLifecycle;

namespace Meshmakers.Octo.Backend.PlatformServices.ContractTests;

/// <summary>
///     In-memory <see cref="ITenantSetupRetryStore" /> with the claim and record rules of the MongoDB store, on a clock the
///     test moves.
/// </summary>
internal sealed class FakeClockTenantSetupRetryStore : ITenantSetupRetryStore
{
    private readonly ConcurrentDictionary<(string ServiceId, string TenantId), TenantSetupRetryRecord> _records = new();

    public DateTime UtcNow { get; set; } = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public TenantSetupRetryRecord? Get(string serviceId, string tenantId) =>
        _records.GetValueOrDefault((serviceId, tenantId));

    public Task RecordFailureAsync(string serviceId, string tenantId, string error,
        CancellationToken cancellationToken = default)
    {
        var record = _records.GetOrAdd((serviceId, tenantId), _ => new TenantSetupRetryRecord
        {
            ServiceId = serviceId, TenantId = tenantId, FirstFailureUtc = UtcNow
        });
        record.LastError = error;
        record.LastAttemptUtc = UtcNow;
        record.LeaseOwner = null;
        record.LeaseUntil = null;
        record.AttemptCount++;
        return Task.CompletedTask;
    }

    public Task ClearAsync(string serviceId, string tenantId, CancellationToken cancellationToken = default)
    {
        _records.TryRemove((serviceId, tenantId), out _);
        return Task.CompletedTask;
    }

    public Task<long> ClearAllForTenantAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var keysOfTenant = _records.Keys.Where(key => key.TenantId == tenantId).ToList();
        foreach (var key in keysOfTenant)
        {
            _records.TryRemove(key, out _);
        }

        return Task.FromResult((long)keysOfTenant.Count);
    }

    public Task<TenantSetupRetryRecord?> TryClaimAsync(string serviceId, string leaseOwner, TimeSpan leaseDuration,
        TimeSpan minRetryInterval, int maxAttempts, CancellationToken cancellationToken = default)
    {
        var claimable = _records.Values
            .Where(record => record.ServiceId == serviceId)
            .Where(record => record.AttemptCount < maxAttempts)
            .Where(record => record.LastAttemptUtc < UtcNow - minRetryInterval)
            .Where(record => record.LeaseUntil is null || record.LeaseUntil < UtcNow)
            .OrderBy(record => record.LastAttemptUtc)
            .FirstOrDefault();
        if (claimable is not null)
        {
            claimable.LeaseOwner = leaseOwner;
            claimable.LeaseUntil = UtcNow.Add(leaseDuration);
        }

        return Task.FromResult(claimable);
    }

    public Task ReleaseLeaseAsync(string serviceId, string tenantId, string leaseOwner,
        CancellationToken cancellationToken = default)
    {
        if (_records.TryGetValue((serviceId, tenantId), out var record) && record.LeaseOwner == leaseOwner)
        {
            record.LeaseOwner = null;
            record.LeaseUntil = null;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<TenantSetupRetryRecord>> ListAsync(string? serviceId = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<TenantSetupRetryRecord>>(
            _records.Values.Where(record => serviceId is null || record.ServiceId == serviceId).ToList());
}
