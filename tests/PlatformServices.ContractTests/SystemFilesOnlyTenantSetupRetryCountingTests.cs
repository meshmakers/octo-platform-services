using Meshmakers.Octo.Backend.PlatformServices.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meshmakers.Octo.Backend.PlatformServices.ContractTests;

/// <summary>
///     What counts as an attempt of the System.Files setup retry: the first real failure and every scheduled retry, never a
///     failure from a tenant lifecycle event. Driven on a fake clock with the bounds of the base creator's retry loop.
/// </summary>
public class SystemFilesOnlyTenantSetupRetryCountingTests
{
    private const string Service = "platform-services";
    private const string Tenant = "eventheavy";
    private const string LeaseOwner = "pod-a";
    private const int MaxAttempts = 10;
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryTick = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan EventSpacing = TimeSpan.FromSeconds(2);

    private readonly FakeClockTenantSetupRetryStore _durableStore = new();
    private readonly SystemFilesOnlyTenantSetupRetryStore _store;

    public SystemFilesOnlyTenantSetupRetryCountingTests()
    {
        _store = new SystemFilesOnlyTenantSetupRetryStore(_durableStore, NullLogger.Instance);
    }

    [Fact]
    public async Task EventHeavyTenant_ManyEventFailuresWithinSeconds_KeepTheFirstAttemptOnly()
    {
        await FailFilesSetupAsync();

        for (var eventNumber = 0; eventNumber < 50; eventNumber++)
        {
            _durableStore.UtcNow += TimeSpan.FromMilliseconds(100);
            await FailFilesSetupAsync();
        }

        Assert.Equal(1, _durableStore.Get(Service, Tenant)!.AttemptCount);
    }

    [Fact]
    public async Task PersistentFailure_CountsOneAttemptPerScheduledRetry_AtTheRetryCadence()
    {
        var firstFailureAt = _durableStore.UtcNow;
        await FailFilesSetupAsync();
        var scheduledRetryTimes = new List<DateTime>();
        var nextTickAt = firstFailureAt + RetryTick;
        var simulationEnd = firstFailureAt + TimeSpan.FromMinutes(30);

        while (_durableStore.UtcNow < simulationEnd)
        {
            _durableStore.UtcNow += EventSpacing;
            await FailFilesSetupAsync();

            if (_durableStore.UtcNow >= nextTickAt)
            {
                nextTickAt += RetryTick;
                if (await RunScheduledRetryAsync())
                {
                    scheduledRetryTimes.Add(_durableStore.UtcNow);
                    Assert.Equal(1 + scheduledRetryTimes.Count, _durableStore.Get(Service, Tenant)!.AttemptCount);
                }
            }
        }

        Assert.Equal(MaxAttempts - 1, scheduledRetryTimes.Count);
        Assert.Equal(MaxAttempts, _durableStore.Get(Service, Tenant)!.AttemptCount);
        var attemptTimes = scheduledRetryTimes.Prepend(firstFailureAt).ToList();
        var gapsBetweenAttempts = attemptTimes.Zip(attemptTimes.Skip(1), (earlier, later) => later - earlier);
        Assert.All(gapsBetweenAttempts, gap => Assert.InRange(gap, RetryInterval, RetryInterval + RetryTick));
    }

    [Fact]
    public async Task ClearOfASuccessfulSetup_RemovesTheRecord_AndALaterFailureStartsAtAttemptOne()
    {
        await FailFilesSetupAsync();
        _durableStore.UtcNow += RetryInterval + RetryTick;
        await _store.TryClaimAsync(Service, LeaseOwner, LeaseDuration, RetryInterval, MaxAttempts,
            TestContext.Current.CancellationToken);

        await _store.ClearAsync(Service, Tenant, TestContext.Current.CancellationToken);
        Assert.Null(_durableStore.Get(Service, Tenant));

        _durableStore.UtcNow += TimeSpan.FromSeconds(1);
        await FailFilesSetupAsync();
        await FailFilesSetupAsync();
        Assert.Equal(1, _durableStore.Get(Service, Tenant)!.AttemptCount);
    }

    private async Task<bool> RunScheduledRetryAsync()
    {
        var claimed = await _store.TryClaimAsync(Service, LeaseOwner, LeaseDuration, RetryInterval, MaxAttempts,
            TestContext.Current.CancellationToken);
        if (claimed is null)
        {
            return false;
        }

        await FailFilesSetupAsync();
        return true;
    }

    private Task FailFilesSetupAsync()
    {
        var error = new SystemFilesSetupException(Tenant, "the tenant's System model is too old").Message;
        SystemFilesOnlyTenantSetupRetryStore.MarkFilesFailure(Tenant);
        return _store.RecordFailureAsync(Service, Tenant, error, TestContext.Current.CancellationToken);
    }
}
