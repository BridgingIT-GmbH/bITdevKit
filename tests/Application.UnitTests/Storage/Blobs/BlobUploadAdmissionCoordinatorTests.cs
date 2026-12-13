// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

using System.Diagnostics.Metrics;
using System.Threading.RateLimiting;
using BridgingIT.DevKit.Application.Storage;
using Microsoft.Extensions.Time.Testing;

/// <summary>Exercises upload admission, queueing, and active upload accounting.</summary>
/// <example><code>await new BlobUploadAdmissionCoordinatorTests().AcquireAsync_WithManyQueuedUploads_KeepsActiveCountWithinLimit();</code></example>
[UnitTest("Application.Storage")]
[Collection(ProcessWideStateTestCollection.Name)]
public class BlobUploadAdmissionCoordinatorTests
{
    private static readonly UploadConcurrencyBlobStoreClientBehaviorOptions Options = new()
    {
        MaxConcurrentUploads = 1,
        MaxQueuedUploads = 2,
        QueueWaitTimeout = TimeSpan.FromMinutes(1)
    };

    /// <summary>Checks that active upload snapshots and metrics stay within the store limit under contention.</summary>
    /// <example><code>await tests.AcquireAsync_WithManyQueuedUploads_KeepsActiveCountWithinLimit();</code></example>
    [Fact]
    public async Task AcquireAsync_WithManyQueuedUploads_KeepsActiveCountWithinLimit()
    {
        const int limit = 4;
        const int uploadCount = 2000;
        const string store = "reports";
        var options = new UploadConcurrencyBlobStoreClientBehaviorOptions
        {
            MaxConcurrentUploads = limit,
            MaxQueuedUploads = uploadCount,
            QueueWaitTimeout = TimeSpan.FromMinutes(1)
        };
        using var meterFactory = new CoordinatorMeterFactory();
        var meter = meterFactory.Create(new(Metrics.MeterName));
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter == meter && instrument.Name == "bdk_blobstorage_uploads_active")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        var metricLock = new Lock();
        var metricActive = 0L;
        var metricPeak = 0L;
        listener.SetMeasurementEventCallback<long>((_, delta, _, _) =>
        {
            if (delta < 0)
            {
                // Give waiting continuations a chance to run during a permit handoff.
                Thread.Yield();
            }

            lock (metricLock)
            {
                metricActive += delta;
                metricPeak = Math.Max(metricPeak, metricActive);
            }
        });
        listener.Start();
        using var sut = new BlobUploadAdmissionCoordinator(metricsService: new MetricsService(meterFactory));
        var initialLeases = await Task.WhenAll(Enumerable.Range(0, limit)
            .Select(_ => sut.AcquireAsync(store, options, CancellationToken.None).AsTask()));
        var uploads = Enumerable.Range(0, uploadCount).Select(async _ =>
        {
            await using var lease = await sut.AcquireAsync(store, options, CancellationToken.None);
            lease.IsAcquired.ShouldBeTrue();
            var active = sut.GetSnapshots().Single().ActiveUploads;
            await Task.Yield();
            return active;
        }).ToArray();

        var queued = sut.GetSnapshots().Single().QueuedUploads;
        await Task.WhenAll(initialLeases.Select(lease => Task.Run(async () => await lease.DisposeAsync())));
        var activeCounts = await Task.WhenAll(uploads);

        queued.ShouldBe(uploadCount);
        activeCounts.Max().ShouldBeLessThanOrEqualTo(limit);
        sut.GetSnapshots().Single().ActiveUploads.ShouldBe(0);
        metricPeak.ShouldBe(limit);
        metricActive.ShouldBe(0);
    }

    /// <summary>Checks that the accounting callback runs while the limiter still holds the permit.</summary>
    /// <example><code>await tests.DisposeAsync_WithAcquiredLease_UpdatesAccountingBeforeReturningPermit();</code></example>
    [Fact]
    public async Task DisposeAsync_WithAcquiredLease_UpdatesAccountingBeforeReturningPermit()
    {
        using var limiter = new ConcurrencyLimiter(new ConcurrencyLimiterOptions { PermitLimit = 1 });
        var permitAvailableDuringCallback = false;
        var sut = BlobUploadAdmissionLease.Acquired(limiter.AttemptAcquire(), () =>
        {
            using var next = limiter.AttemptAcquire();
            permitAvailableDuringCallback = next.IsAcquired;
        }, TimeSpan.Zero);

        await sut.DisposeAsync();

        permitAvailableDuringCallback.ShouldBeFalse();
        using var available = limiter.AttemptAcquire();
        available.IsAcquired.ShouldBeTrue();
    }

    [Fact]
    public async Task AcquireAsync_WhenPermitReleased_AdmitsOldestWaiterFirst()
    {
        using var sut = new BlobUploadAdmissionCoordinator();
        Task<BlobUploadAdmissionLease> firstWaiter;
        Task<BlobUploadAdmissionLease> secondWaiter;
        await using (var active = await sut.AcquireAsync("reports", Options, CancellationToken.None))
        {
            active.IsAcquired.ShouldBeTrue();
            firstWaiter = sut.AcquireAsync("reports", Options, CancellationToken.None).AsTask();
            secondWaiter = sut.AcquireAsync("reports", Options, CancellationToken.None).AsTask();

            sut.GetSnapshots().Single().QueuedUploads.ShouldBe(2);
        }

        await using (var first = await firstWaiter)
        {
            first.IsAcquired.ShouldBeTrue();
            secondWaiter.IsCompleted.ShouldBeFalse();
        }

        await using var second = await secondWaiter;
        second.IsAcquired.ShouldBeTrue();
    }

    [Fact]
    public async Task AcquireAsync_WhenQueueFull_ReturnsOverloadedErrorImmediately()
    {
        var options = new UploadConcurrencyBlobStoreClientBehaviorOptions
        {
            MaxConcurrentUploads = 1,
            MaxQueuedUploads = 1,
            QueueWaitTimeout = TimeSpan.FromMinutes(1)
        };
        using var sut = new BlobUploadAdmissionCoordinator();
        Task<BlobUploadAdmissionLease> queued;
        await using (var active = await sut.AcquireAsync("reports", options, CancellationToken.None))
        {
            active.IsAcquired.ShouldBeTrue();
            queued = sut.AcquireAsync("reports", options, CancellationToken.None).AsTask();

            await using var rejected = await sut.AcquireAsync("reports", options, CancellationToken.None);

            rejected.IsAcquired.ShouldBeFalse();
            rejected.Error.ShouldBeOfType<BlobStoreUploadOverloadedError>();
        }

        await using var admitted = await queued;
        admitted.IsAcquired.ShouldBeTrue();
    }

    [Fact]
    public async Task AcquireAsync_WhenQueueWaitExpires_ReturnsAdmissionTimeoutError()
    {
        var time = new FakeTimeProvider();
        using var sut = new BlobUploadAdmissionCoordinator(time);
        await using var active = await sut.AcquireAsync("reports", Options, CancellationToken.None);
        var queued = sut.AcquireAsync("reports", Options, CancellationToken.None).AsTask();

        time.Advance(Options.QueueWaitTimeout);
        await using var result = await queued;

        result.IsAcquired.ShouldBeFalse();
        result.Error.ShouldBeOfType<BlobStoreUploadAdmissionTimeoutError>();
        sut.GetSnapshots().Single().QueuedUploads.ShouldBe(0);
    }

    [Fact]
    public async Task AcquireAsync_WhenCallerCancels_ThrowsAndRemovesWaiter()
    {
        using var sut = new BlobUploadAdmissionCoordinator();
        await using var active = await sut.AcquireAsync("reports", Options, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var queued = sut.AcquireAsync("reports", Options, cancellation.Token).AsTask();

        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(queued);
        sut.GetSnapshots().Single().QueuedUploads.ShouldBe(0);
    }

    [Fact]
    public async Task AcquireAsync_WhenCallerIsAlreadyCanceled_ThrowsWithoutAcquiringPermit()
    {
        using var sut = new BlobUploadAdmissionCoordinator();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var acquire = sut.AcquireAsync(
            "reports",
            Options,
            cancellation.Token).AsTask();

        await Should.ThrowAsync<OperationCanceledException>(acquire);
        sut.GetSnapshots().ShouldBeEmpty();
    }

    [Fact]
    public async Task AcquireAsync_NormalizesCaseAndKeepsDifferentStoresIndependent()
    {
        using var sut = new BlobUploadAdmissionCoordinator();
        Task<BlobUploadAdmissionLease> sameStore;
        await using (var first = await sut.AcquireAsync(" Reports ", Options, CancellationToken.None))
        {
            first.IsAcquired.ShouldBeTrue();
            sameStore = sut.AcquireAsync("REPORTS", Options, CancellationToken.None).AsTask();
            await using var otherStore = await sut.AcquireAsync("archive", Options, CancellationToken.None);

            otherStore.IsAcquired.ShouldBeTrue();
            sameStore.IsCompleted.ShouldBeFalse();
            sut.GetSnapshots().Select(snapshot => snapshot.StoreName)
                .ShouldBe(["archive", "reports"]);
        }

        await using var admitted = await sameStore;
        admitted.IsAcquired.ShouldBeTrue();
    }

    [Fact]
    public async Task Dispose_WhenAcquisitionIsQueued_CompletesWaiterAndRejectsNewCalls()
    {
        var sut = new BlobUploadAdmissionCoordinator();
        await using var active = await sut.AcquireAsync("reports", Options, CancellationToken.None);
        var queued = sut.AcquireAsync("reports", Options, CancellationToken.None).AsTask();

        sut.Dispose();

        await Should.ThrowAsync<ObjectDisposedException>(queued);
        await Should.ThrowAsync<ObjectDisposedException>(async () =>
            await sut.AcquireAsync("reports", Options, CancellationToken.None));
    }

    [Fact]
    public async Task AcquireAsync_WhenStoreLimitsDiffer_ThrowsInvalidOperationException()
    {
        using var sut = new BlobUploadAdmissionCoordinator();
        await using var active = await sut.AcquireAsync("reports", Options, CancellationToken.None);
        var different = new UploadConcurrencyBlobStoreClientBehaviorOptions
        {
            MaxConcurrentUploads = 2,
            MaxQueuedUploads = Options.MaxQueuedUploads,
            QueueWaitTimeout = Options.QueueWaitTimeout
        };

        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await sut.AcquireAsync("reports", different, CancellationToken.None));
    }

    [Fact]
    public async Task AcquireAsync_WhenMetricListenerThrows_DoesNotLeakQueueOrPermits()
    {
        using var meterFactory = new CoordinatorMeterFactory();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Name is "bdk_blobstorage_uploads_active" or "bdk_blobstorage_uploads_queued")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated metric listener failure"));
        listener.Start();
        using var sut = new BlobUploadAdmissionCoordinator(
            metricsService: new MetricsService(meterFactory));

        Task<BlobUploadAdmissionLease> queued;
        await using (var active = await sut.AcquireAsync("reports", Options, CancellationToken.None))
        {
            active.IsAcquired.ShouldBeTrue();
            queued = sut.AcquireAsync("reports", Options, CancellationToken.None).AsTask();

            sut.GetSnapshots().Single().QueuedUploads.ShouldBe(1);
        }

        await using (var admitted = await queued)
        {
            admitted.IsAcquired.ShouldBeTrue();
        }

        var snapshot = sut.GetSnapshots().Single();
        snapshot.ActiveUploads.ShouldBe(0);
        snapshot.QueuedUploads.ShouldBe(0);
    }

    private sealed class CoordinatorMeterFactory : IMeterFactory
    {
        private readonly Meter meter = new(Metrics.MeterName);

        public Meter Create(MeterOptions options) => this.meter;

        public void Dispose() => this.meter.Dispose();
    }
}
