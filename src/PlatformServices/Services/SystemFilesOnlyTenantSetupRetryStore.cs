using System.Collections.Concurrent;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantLifecycle;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Backend.PlatformServices.Services;

/// <summary>
///     Limits the durable setup-retry queue (AB#4690) to System.Files failures (AB#6480). The base creator records <b>every</b>
///     exception of <c>SetupTenantAsync</c> in the store it is given; handing it the engine's store as is would also retry and
///     re-record System.UI blueprint failures and every other setup error at each cold start - a behaviour change beyond Files.
///     This wrapper forwards everything unchanged (claim, release, clear, list) except <see cref="RecordFailureAsync" />,
///     which counts an attempt only for the first System.Files failure of a tenant that is not queued yet and for the failure
///     of a scheduled retry this wrapper claimed (whatever its cause - the attempt is counted and the lease released). A
///     failure of a queued tenant outside a claimed retry (a tenant lifecycle event, the base's in-memory retry) is not
///     counted, so the record reaches its maximum only after that many scheduled retries at the retry interval. Other
///     failures keep the earlier behaviour: logged, not retried.
/// </summary>
/// <remarks>
///     The store only receives the exception text, so a System.Files failure is identified by a marker the creator sets for the
///     tenant right before it throws the <see cref="SystemFilesSetupException" /> (typed), with the message prefix of that
///     exception as a fallback.
/// </remarks>
internal sealed class SystemFilesOnlyTenantSetupRetryStore(ITenantSetupRetryStore inner, ILogger logger) : ITenantSetupRetryStore
{
    private static readonly ConcurrentDictionary<string, bool> FilesFailureMarkers = new(StringComparer.OrdinalIgnoreCase);

    private readonly ILogger _logger = logger;
    private readonly ConcurrentDictionary<string, ClaimedRetry> _claimedRetries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Marks the next recorded failure of the tenant as a System.Files failure (typed check).</summary>
    public static void MarkFilesFailure(string tenantId) => FilesFailureMarkers[tenantId] = true;

    /// <inheritdoc />
    public async Task RecordFailureAsync(string serviceId, string tenantId, string error,
        CancellationToken cancellationToken = default)
    {
        var isFilesFailure = FilesFailureMarkers.TryRemove(tenantId, out _)
                             || error.StartsWith(SystemFilesSetupException.MessagePrefix, StringComparison.Ordinal);

        if (_claimedRetries.TryRemove(tenantId, out var claimedRetry))
        {
            await inner.RecordFailureAsync(serviceId, tenantId, error, cancellationToken).ConfigureAwait(false);
            var attempt = claimedRetry.AttemptsBefore + 1;
            if (attempt >= claimedRetry.MaxAttempts)
            {
                _logger.LogError(
                    "Scheduled setup retry of tenant '{TenantId}' failed: attempt {Attempt} of {MaxAttempts}, the retry " +
                    "record has reached its maximum and waits for an operator or a successful setup (tenant event, restart)",
                    tenantId, attempt, claimedRetry.MaxAttempts);
                return;
            }

            _logger.LogWarning(
                "Scheduled setup retry of tenant '{TenantId}' failed: attempt {Attempt} of {MaxAttempts}, retry interval " +
                "{RetryInterval}. Only scheduled retries count; failures from tenant lifecycle events do not",
                tenantId, attempt, claimedRetry.MaxAttempts, claimedRetry.RetryInterval);
            return;
        }

        var isQueued = await TryReadIsQueuedAsync(serviceId, tenantId, isFilesFailure, cancellationToken).ConfigureAwait(false);
        if (isQueued == true)
        {
            _logger.LogInformation(
                "Setup of tenant '{TenantId}' failed outside a scheduled retry while the tenant waits in the setup retry " +
                "queue; the failure is not counted as a retry attempt", tenantId);
            return;
        }

        if (!isFilesFailure)
        {
            return;
        }

        await inner.RecordFailureAsync(serviceId, tenantId, error, cancellationToken).ConfigureAwait(false);
        if (isQueued == false)
        {
            _logger.LogWarning(
                "System.Files setup of tenant '{TenantId}' failed: queued for scheduled retries as attempt 1. Only scheduled " +
                "retries count further attempts; failures from tenant lifecycle events do not", tenantId);
            return;
        }

        _logger.LogWarning(
            "System.Files setup of tenant '{TenantId}' failed and the retry queue could not be read: recorded as attempt 1, " +
            "or as one more attempt if the tenant was already queued. Only scheduled retries count further attempts; " +
            "failures from tenant lifecycle events do not", tenantId);
    }

    private async Task<bool?> TryReadIsQueuedAsync(string serviceId, string tenantId, bool isFilesFailure,
        CancellationToken cancellationToken)
    {
        try
        {
            var queuedRecords = await inner.ListAsync(serviceId, cancellationToken).ConfigureAwait(false);
            return queuedRecords.Any(record => string.Equals(record.TenantId, tenantId, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (isFilesFailure)
            {
                _logger.LogWarning(exception,
                    "Reading the setup retry queue for tenant '{TenantId}' failed; the System.Files failure is recorded " +
                    "anyway, so it may count one extra attempt for a tenant that is already queued", tenantId);
            }
            else
            {
                _logger.LogWarning(exception,
                    "Reading the setup retry queue for tenant '{TenantId}' failed; the failure is not a System.Files " +
                    "failure and is not recorded", tenantId);
            }

            return null;
        }
    }

    /// <inheritdoc />
    public Task ClearAsync(string serviceId, string tenantId, CancellationToken cancellationToken = default)
    {
        _claimedRetries.TryRemove(tenantId, out _);
        return inner.ClearAsync(serviceId, tenantId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<long> ClearAllForTenantAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        _claimedRetries.TryRemove(tenantId, out _);
        return inner.ClearAllForTenantAsync(tenantId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<TenantSetupRetryRecord?> TryClaimAsync(string serviceId, string leaseOwner, TimeSpan leaseDuration,
        TimeSpan minRetryInterval, int maxAttempts, CancellationToken cancellationToken = default)
    {
        var claimed = await inner.TryClaimAsync(serviceId, leaseOwner, leaseDuration, minRetryInterval, maxAttempts,
            cancellationToken).ConfigureAwait(false);
        if (claimed is not null)
        {
            _claimedRetries[claimed.TenantId] = new ClaimedRetry(claimed.AttemptCount, maxAttempts, minRetryInterval);
        }

        return claimed;
    }

    /// <inheritdoc />
    public Task ReleaseLeaseAsync(string serviceId, string tenantId, string leaseOwner,
        CancellationToken cancellationToken = default)
    {
        _claimedRetries.TryRemove(tenantId, out _);
        return inner.ReleaseLeaseAsync(serviceId, tenantId, leaseOwner, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<TenantSetupRetryRecord>> ListAsync(string? serviceId = null,
        CancellationToken cancellationToken = default) =>
        inner.ListAsync(serviceId, cancellationToken);

    private sealed record ClaimedRetry(int AttemptsBefore, int MaxAttempts, TimeSpan RetryInterval);
}
