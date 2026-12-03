using FakeItEasy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Meshmakers.Octo.Backend.PlatformServices.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantLifecycle;
using Xunit;

namespace Meshmakers.Octo.Backend.PlatformServices.ContractTests;

/// <summary>
///     AB#6480: the setup-retry queue of platform-services only takes System.Files failures; every other store operation is
///     forwarded unchanged.
/// </summary>
public class SystemFilesOnlyTenantSetupRetryStoreTests
{
    private const string Service = "svc";
    private readonly ITenantSetupRetryStore _inner = A.Fake<ITenantSetupRetryStore>();
    private readonly SystemFilesOnlyTenantSetupRetryStore _store;

    public SystemFilesOnlyTenantSetupRetryStoreTests()
    {
        A.CallTo(() => _inner.ListAsync(A<string?>._, A<CancellationToken>._))
            .Returns(Task.FromResult<IReadOnlyList<TenantSetupRetryRecord>>([]));
        _store = new SystemFilesOnlyTenantSetupRetryStore(_inner, NullLogger.Instance);
    }

    [Fact]
    public async Task OtherFailure_IsNotRecorded()
    {
        await _store.RecordFailureAsync(Service, "t1", "Blueprint System.UI.TenantCockpit failed", TestContext.Current.CancellationToken);

        A.CallTo(() => _inner.RecordFailureAsync(A<string>._, A<string>._, A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task FilesFailure_ByMarker_IsRecordedOnce()
    {
        SystemFilesOnlyTenantSetupRetryStore.MarkFilesFailure("t2");

        await _store.RecordFailureAsync(Service, "t2", "any text", TestContext.Current.CancellationToken);
        await _store.RecordFailureAsync(Service, "t2", "any other text", TestContext.Current.CancellationToken);

        A.CallTo(() => _inner.RecordFailureAsync(Service, "t2", "any text", A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _inner.RecordFailureAsync(Service, "t2", "any other text", A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task FilesFailure_ByMessagePrefix_IsRecorded()
    {
        var error = new SystemFilesSetupException("t3", "boom").Message;

        await _store.RecordFailureAsync(Service, "t3", error, TestContext.Current.CancellationToken);

        A.CallTo(() => _inner.RecordFailureAsync(Service, "t3", error, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task AnyFailure_OfAClaimedScheduledRetry_IsCounted()
    {
        QueueTenant("t4");
        await ClaimAsync("t4");

        await _store.RecordFailureAsync(Service, "t4", "another error", TestContext.Current.CancellationToken);

        A.CallTo(() => _inner.RecordFailureAsync(Service, "t4", "another error", A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task FilesFailure_FromALifecycleEvent_OfATenantAlreadyInTheQueue_IsNotCounted()
    {
        QueueTenant("t6");
        SystemFilesOnlyTenantSetupRetryStore.MarkFilesFailure("t6");
        var error = new SystemFilesSetupException("t6", "boom").Message;

        await _store.RecordFailureAsync(Service, "t6", error, TestContext.Current.CancellationToken);

        A.CallTo(() => _inner.RecordFailureAsync(A<string>._, A<string>._, A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task OnlyTheFirstFailureAfterAClaim_CountsAsTheScheduledRetry()
    {
        QueueTenant("t7");
        await ClaimAsync("t7");

        await _store.RecordFailureAsync(Service, "t7", "retry failed", TestContext.Current.CancellationToken);
        await _store.RecordFailureAsync(Service, "t7", "event failed", TestContext.Current.CancellationToken);

        A.CallTo(() => _inner.RecordFailureAsync(Service, "t7", "retry failed", A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _inner.RecordFailureAsync(Service, "t7", "event failed", A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task ReleasedOrClearedClaim_NoLongerCountsALaterEventFailure()
    {
        QueueTenant("t8");
        var cancellationToken = TestContext.Current.CancellationToken;
        await ClaimAsync("t8");
        await _store.ReleaseLeaseAsync(Service, "t8", "owner", cancellationToken);
        await _store.RecordFailureAsync(Service, "t8", "after release", cancellationToken);
        await ClaimAsync("t8");
        await _store.ClearAsync(Service, "t8", cancellationToken);
        await _store.RecordFailureAsync(Service, "t8", "after clear", cancellationToken);

        A.CallTo(() => _inner.RecordFailureAsync(A<string>._, A<string>._, A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task FirstFilesFailure_WhenTheQueueReadFails_IsStillRecorded()
    {
        FailQueueRead();
        var error = new SystemFilesSetupException("t9", "boom").Message;

        await _store.RecordFailureAsync(Service, "t9", error, TestContext.Current.CancellationToken);

        A.CallTo(() => _inner.RecordFailureAsync(Service, "t9", error, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task OtherFailure_WhenTheQueueReadFails_IsNotRecordedAndDoesNotThrow()
    {
        FailQueueRead();

        await _store.RecordFailureAsync(Service, "t10", "Blueprint System.UI.TenantCockpit failed",
            TestContext.Current.CancellationToken);

        A.CallTo(() => _inner.RecordFailureAsync(A<string>._, A<string>._, A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task QueueReadFailure_WarningSaysWhetherTheFailureIsRecorded()
    {
        FailQueueRead();
        var recordingLogger = new RecordingLogger();
        var storeWithRecordingLogger = new SystemFilesOnlyTenantSetupRetryStore(_inner, recordingLogger);
        var filesError = new SystemFilesSetupException("t11", "boom").Message;

        await storeWithRecordingLogger.RecordFailureAsync(Service, "t11", filesError, TestContext.Current.CancellationToken);
        await storeWithRecordingLogger.RecordFailureAsync(Service, "t12", "Blueprint System.UI.TenantCockpit failed",
            TestContext.Current.CancellationToken);

        var filesWarning = Assert.Single(recordingLogger.Warnings, warning => warning.StartsWith("Reading the setup retry queue for tenant 't11'", StringComparison.Ordinal));
        Assert.Contains("System.Files failure is recorded anyway", filesWarning);
        var otherWarning = Assert.Single(recordingLogger.Warnings, warning => warning.StartsWith("Reading the setup retry queue for tenant 't12'", StringComparison.Ordinal));
        Assert.Contains("not a System.Files failure and is not recorded", otherWarning);
        Assert.DoesNotContain("recorded anyway", otherWarning);
        var recordedWarning = Assert.Single(recordingLogger.Warnings,
            warning => warning.StartsWith("System.Files setup of tenant 't11'", StringComparison.Ordinal));
        Assert.Contains("or as one more attempt if the tenant was already queued", recordedWarning);
    }

    [Fact]
    public async Task FirstFilesFailure_OfATenantNotQueued_IsLoggedAsAttemptOne()
    {
        var recordingLogger = new RecordingLogger();
        var storeWithRecordingLogger = new SystemFilesOnlyTenantSetupRetryStore(_inner, recordingLogger);
        var filesError = new SystemFilesSetupException("t14", "boom").Message;

        await storeWithRecordingLogger.RecordFailureAsync(Service, "t14", filesError, TestContext.Current.CancellationToken);

        var recordedWarning = Assert.Single(recordingLogger.Warnings);
        Assert.Contains("queued for scheduled retries as attempt 1", recordedWarning);
        Assert.DoesNotContain("could not be read", recordedWarning);
    }

    [Fact]
    public async Task CancellationDuringTheQueueRead_IsRethrownAndNothingIsRecorded()
    {
        using var cancellationSource = new CancellationTokenSource();
        await cancellationSource.CancelAsync();
        A.CallTo(() => _inner.ListAsync(Service, A<CancellationToken>._))
            .ThrowsAsync(new OperationCanceledException(cancellationSource.Token));
        var error = new SystemFilesSetupException("t13", "boom").Message;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _store.RecordFailureAsync(Service, "t13", error, cancellationSource.Token));

        A.CallTo(() => _inner.RecordFailureAsync(A<string>._, A<string>._, A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private void FailQueueRead() =>
        A.CallTo(() => _inner.ListAsync(Service, A<CancellationToken>._))
            .ThrowsAsync(new TimeoutException("queue read timed out"));

    private void QueueTenant(string tenantId) =>
        A.CallTo(() => _inner.ListAsync(Service, A<CancellationToken>._)).Returns(Task.FromResult<IReadOnlyList<TenantSetupRetryRecord>>(
            [new TenantSetupRetryRecord { ServiceId = Service, TenantId = tenantId }]));

    private async Task ClaimAsync(string tenantId)
    {
        A.CallTo(() => _inner.TryClaimAsync(Service, "owner", A<TimeSpan>._, A<TimeSpan>._, 10, A<CancellationToken>._))
            .Returns(Task.FromResult<TenantSetupRetryRecord?>(new TenantSetupRetryRecord { ServiceId = Service, TenantId = tenantId }));
        await _store.TryClaimAsync(Service, "owner", TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(60), 10,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ClaimClearReleaseList_AreForwardedUnchanged()
    {
        var record = new TenantSetupRetryRecord { ServiceId = Service, TenantId = "t5" };
        A.CallTo(() => _inner.TryClaimAsync(Service, "owner", A<TimeSpan>._, A<TimeSpan>._, 10, A<CancellationToken>._))
            .Returns(Task.FromResult<TenantSetupRetryRecord?>(record));
        var ct = TestContext.Current.CancellationToken;

        var claimed = await _store.TryClaimAsync(Service, "owner", TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(60), 10, ct);
        await _store.ClearAsync(Service, "t5", ct);
        await _store.ClearAllForTenantAsync("t5", ct);
        await _store.ReleaseLeaseAsync(Service, "t5", "owner", ct);
        await _store.ListAsync(Service, ct);

        Assert.Same(record, claimed);
        A.CallTo(() => _inner.ClearAsync(Service, "t5", ct)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _inner.ClearAllForTenantAsync("t5", ct)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _inner.ReleaseLeaseAsync(Service, "t5", "owner", ct)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _inner.ListAsync(Service, ct)).MustHaveHappened();
    }
}
