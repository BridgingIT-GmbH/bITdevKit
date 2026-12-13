// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Application.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

[UnitTest("Application")]
[Collection(ProcessWideStateTestCollection.Name)]
public sealed class BlobStoreClientBehaviorTests
{
    [Fact]
    public async Task CreateClient_WithRegisteredBehaviors_WrapsNamedClientsInRegistrationOrder()
    {
        // Arrange
        var events = new List<string>();
        var reportsProvider = CreateProvider();
        var mediaProvider = CreateProvider();
        reportsProvider.ExistsAsync(Arg.Any<BlobKey>(), Arg.Any<CancellationToken>())
            .Returns(Result<bool>.Success(true));
        mediaProvider.ExistsAsync(Arg.Any<BlobKey>(), Arg.Any<CancellationToken>())
            .Returns(Result<bool>.Success(true));
        var services = new ServiceCollection();
        services.AddBlobStorage()
            .WithBehavior((inner, _, name) => new RecordingBlobStoreClientBehavior("outer", name, events, inner))
            .WithBehavior((inner, _, name) => new RecordingBlobStoreClientBehavior("inner", name, events, inner))
            .WithClient("reports", _ => reportsProvider)
            .WithClient("media", _ => mediaProvider);
        await using var serviceProvider = services.BuildServiceProvider();
        var factory = serviceProvider.GetRequiredService<IBlobStoreClientFactory>();

        // Act
        await factory.CreateClient("reports").ExistsAsync(new BlobKey("reports", "probe"));
        await factory.CreateClient("media").ExistsAsync(new BlobKey("media", "probe"));

        // Assert
        events.ShouldBe([
            "reports:outer:before:exists",
            "reports:inner:before:exists",
            "reports:inner:after:exists",
            "reports:outer:after:exists",
            "media:outer:before:exists",
            "media:inner:before:exists",
            "media:inner:after:exists",
            "media:outer:after:exists"
        ]);
    }

    [Fact]
    public async Task LoggingBehavior_WithSensitiveModels_LogsNamesButNotContentTokensOrPropertyValues()
    {
        // Arrange
        var loggerProvider = new RecordingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(loggerProvider).SetMinimumLevel(LogLevel.Debug));
        var inner = new ScriptedBlobStoreClient
        {
            Upload = _ => Result<BlobInfo>.Success(new BlobInfo
            {
                Key = new BlobKey("reports", "secret/blob/name.txt"),
                Length = 20
            }),
            List = _ => Result<BlobPage>.Success(new BlobPage())
        };

        var sut = new LoggingBlobStoreClientBehavior(loggerFactory, inner, "reports");

        // Act
        await sut.UploadAsync(new BlobUpload
        {
            Key = new BlobKey("reports", "secret/blob/name.txt"),
            Content = new MemoryStream([.. "super-secret-content"u8]),
            Properties = new PropertyBag
            {
                ["tenant"] = "tenant-42",
                ["secret"] = "secret-property-value"
            }
        });
        await sut.ListPageAsync(new BlobQuery
        {
            Container = "reports",
            Prefix = "secret/blob/",
            ContinuationToken = "raw-continuation-token",
            Take = 10
        });

        // Assert
        var text = string.Join(Environment.NewLine, loggerProvider.Messages);
        text.ShouldContain("blobclient");
        text.ShouldContain("secret/blob/name.txt");
        text.ShouldContain("secret/blob/");
        text.ShouldNotContain("super-secret-content");
        text.ShouldNotContain("raw-continuation-token");
        text.ShouldNotContain("secret-property-value");
        text.ShouldNotContain("tenant-42");
    }

    [Fact]
    public async Task MetricsBehavior_WithUpload_RecordsBytesPerSecond()
    {
        // Arrange
        using var meterFactory = new TestMeterFactory();
        using var recorder = new RecordingMetrics();
        var sut = new MetricsBlobStoreClientBehavior(
            new ScriptedBlobStoreClient
            {
                UploadHandlerAsync = async (upload, _) =>
                {
                    await Task.Delay(20);
                    return Result<BlobInfo>.Success(new BlobInfo { Key = upload.Key, Length = 4096 });
                }
            },
            new MetricsService(meterFactory),
            "reports");

        // Act
        await sut.UploadAsync(new BlobUpload { Key = new BlobKey("reports", "a.bin"), Content = new MemoryStream(new byte[4096]) });

        // Assert
        recorder.CounterSum("bdk_blobstorage_items").ShouldBe(1);
        var rates = recorder.HistogramValues("bdk_blobstorage_bytes_per_second");
        rates.Count.ShouldBe(1);
        rates.Single().ShouldBeGreaterThan(0);
        rates.Single().ShouldBeLessThan(4096 / 0.015); // 20 ms delay bounds the rate
    }

    [Fact]
    public async Task MetricsBehavior_WithInMemoryDownload_RecordsBytesPerSecondOnce()
    {
        // Arrange
        using var meterFactory = new TestMeterFactory();
        using var recorder = new RecordingMetrics();
        var sut = new MetricsBlobStoreClientBehavior(
            new ScriptedBlobStoreClient
            {
                Download = key => Result<BlobDownload>.Success(new BlobDownload
                {
                    Content = new MemoryStream(new byte[2048]),
                    Info = new BlobInfo { Key = key, Length = 2048 }
                })
            },
            new MetricsService(meterFactory),
            "reports");

        // Act
        await using var download = (await sut.DownloadAsync(new BlobKey("reports", "a.bin"))).Value;

        // Assert
        recorder.CounterSum("bdk_blobstorage_items").ShouldBe(1);
        recorder.HistogramValues("bdk_blobstorage_bytes_per_second").Count.ShouldBe(1);
        download.Content.ShouldBeOfType<MemoryStream>();
    }

    [Fact]
    public async Task MetricsBehavior_WithStreamingDownload_RecordsBytesPerSecondWhenDisposed()
    {
        // Arrange
        using var meterFactory = new TestMeterFactory();
        using var recorder = new RecordingMetrics();
        var content = Enumerable.Range(0, 3000).Select(i => (byte)i).ToArray();
        var sut = new MetricsBlobStoreClientBehavior(
            new ScriptedBlobStoreClient
            {
                Download = key => Result<BlobDownload>.Success(new BlobDownload
                {
                    Content = new BufferedStream(new MemoryStream(content)),
                    Info = new BlobInfo { Key = key, Length = content.Length }
                })
            },
            new MetricsService(meterFactory),
            "reports");

        // Act
        var download = (await sut.DownloadAsync(new BlobKey("reports", "a.bin"))).Value;
        using var target = new MemoryStream();
        await download.Content.CopyToAsync(target);
        var recordedBeforeDispose = recorder.HistogramCount("bdk_blobstorage_bytes_per_second");
        await download.DisposeAsync();
        await download.DisposeAsync();

        // Assert
        target.ToArray().ShouldBe(content);
        recordedBeforeDispose.ShouldBe(0);
        recorder.HistogramValues("bdk_blobstorage_bytes_per_second").Count.ShouldBe(1);
        recorder.HistogramValues("bdk_blobstorage_bytes_per_second").Single().ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task MetricsBehavior_WithStreamingDownloadNeverRead_DoesNotRecordBytesPerSecond()
    {
        // Arrange
        using var meterFactory = new TestMeterFactory();
        using var recorder = new RecordingMetrics();
        var sut = new MetricsBlobStoreClientBehavior(
            new ScriptedBlobStoreClient
            {
                Download = key => Result<BlobDownload>.Success(new BlobDownload
                {
                    Content = new BufferedStream(new MemoryStream(new byte[10])),
                    Info = new BlobInfo { Key = key, Length = 10 }
                })
            },
            new MetricsService(meterFactory),
            "reports");

        // Act
        await (await sut.DownloadAsync(new BlobKey("reports", "a.bin"))).Value.DisposeAsync();

        // Assert
        recorder.HistogramCount("bdk_blobstorage_bytes_per_second").ShouldBe(0);
    }

    [Fact]
    public async Task MetricsBehavior_WithFailedOrEmptyTransfers_DoesNotRecordBytesPerSecond()
    {
        // Arrange
        using var meterFactory = new TestMeterFactory();
        using var recorder = new RecordingMetrics();
        var sut = new MetricsBlobStoreClientBehavior(
            new ScriptedBlobStoreClient
            {
                Upload = upload => Result<BlobInfo>.Success(new BlobInfo { Key = upload.Key, Length = 0 })
            },
            new MetricsService(meterFactory),
            "reports");

        // Act
        await sut.UploadAsync(new BlobUpload { Key = new BlobKey("reports", "empty.bin"), Content = new MemoryStream() });
        await sut.DownloadAsync(new BlobKey("reports", "missing.bin"));

        // Assert
        recorder.HistogramCount("bdk_blobstorage_bytes_per_second").ShouldBe(0);
    }

    [Fact]
    public async Task MetricsBehavior_WithOperations_EmitsExpectedLowCardinalityMetrics()
    {
        // Arrange
        using var meterFactory = new TestMeterFactory();
        using var recorder = new RecordingMetrics();
        var metrics = new MetricsBlobStoreClientBehavior(
            new ScriptedBlobStoreClient
            {
                Upload = _ => Result<BlobInfo>.Success(new BlobInfo
                {
                    Key = new BlobKey("reports", "secret/blob/name.txt"),
                    Length = 7
                }),
                List = _ => Result<BlobPage>.Success(new BlobPage
                {
                    Items =
                    [
                        new BlobInfo { Key = new BlobKey("reports", "a.txt") },
                        new BlobInfo { Key = new BlobKey("reports", "b.txt") }

                    ]
                }),
                Exists = _ => Result<bool>.Failure(new BlobStoreSizeLimitExceededError(12, 10))
            },
            new MetricsService(meterFactory),
            "reports");

        // Act
        await metrics.UploadAsync(new BlobUpload
        {
            Key = new BlobKey("reports", "secret/blob/name.txt"),
            Content = new MemoryStream([1, 2, 3]),
            Properties = new PropertyBag { ["tenant"] = "tenant-42" }
        });
        await metrics.ListPageAsync(new BlobQuery
        {
            Container = "reports",
            Prefix = "secret/blob/",
            ContinuationToken = "raw-continuation-token"
        });
        await metrics.ExistsAsync(new BlobKey("reports", "missing.txt"));

        // Assert
        recorder.CounterSum("bdk_blobstorage_operations").ShouldBe(3);
        recorder.HistogramCount("bdk_blobstorage_operation_duration").ShouldBe(3);
        recorder.CounterSum("bdk_blobstorage_operation_failures").ShouldBe(1);
        recorder.CounterSum("bdk_blobstorage_bytes").ShouldBe(7);
        recorder.CounterSum("bdk_blobstorage_list_items").ShouldBe(2);
        recorder.CounterSum("bdk_blobstorage_size_limit_failures").ShouldBe(1);
        recorder.AllTagKeys.ShouldBeSubsetOf(["operation", "store", "node_id", "run_id"]);
        recorder.AllTagValues.ShouldNotContain("secret/blob/name.txt");
        recorder.AllTagValues.ShouldNotContain("raw-continuation-token");
        recorder.AllTagValues.ShouldNotContain("tenant-42");
        recorder.AllTagValues.ShouldNotContain("secret-property-value");
        recorder.AllTagKeys.ShouldNotContain("user");
        recorder.AllTagKeys.ShouldNotContain("tenant");
    }

    [Fact]
    public async Task MetricsBehavior_WithRetryAndTimeout_EmitsRetryAndTimeoutMetrics()
    {
        // Arrange
        using var meterFactory = new TestMeterFactory();
        using var recorder = new RecordingMetrics();
        var retryAttempts = 0;
        var retryInner = new ScriptedBlobStoreClient
        {
            Exists = _ => ++retryAttempts == 1
                ? Result<bool>.Failure(new BlobStoreProviderError("transient", isTransient: true))
                : Result<bool>.Success(true)
        };

        var retry = new RetryBlobStoreClientBehavior(
            retryInner,
            new RetryBlobStoreClientBehaviorOptions { Attempts = 2, Backoff = TimeSpan.Zero },
            "reports");
        var metricsWithRetry = new MetricsBlobStoreClientBehavior(retry, new MetricsService(meterFactory), "reports");
        var timeout = new TimeoutBlobStoreClientBehavior(
            new ScriptedBlobStoreClient
            {
                ExistsHandlerAsync = async (_, token) =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), token);
                    return Result<bool>.Success(true);
                }
            },
            new TimeoutBlobStoreClientBehaviorOptions { Timeout = TimeSpan.FromMilliseconds(20) },
            "reports");
        var metricsWithTimeout = new MetricsBlobStoreClientBehavior(timeout, new MetricsService(meterFactory), "reports");

        // Act
        await metricsWithRetry.ExistsAsync(new BlobKey("reports", "probe"));
        await metricsWithTimeout.ExistsAsync(new BlobKey("reports", "slow"));

        // Assert
        recorder.CounterSum("bdk_blobstorage_retries").ShouldBe(1);
        recorder.CounterSum("bdk_blobstorage_timeouts").ShouldBe(1);
    }

    [Fact]
    public async Task MetricsBehavior_WhenMetricListenerThrows_DoesNotAlterStorageOperation()
    {
        // Arrange
        using var meterFactory = new TestMeterFactory();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Name.StartsWith("bdk_blobstorage_", StringComparison.Ordinal))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated metric listener failure"));
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
            throw new InvalidOperationException("simulated metric listener failure"));
        listener.Start();
        var innerInvoked = false;
        var sut = new MetricsBlobStoreClientBehavior(
            new ScriptedBlobStoreClient
            {
                Exists = _ =>
                {
                    innerInvoked = true;
                    return Result<bool>.Success(true);
                }
            },
            new MetricsService(meterFactory),
            "reports");

        // Act
        var result = await sut.ExistsAsync(new BlobKey("reports", "probe"));

        // Assert
        result.IsSuccess.ShouldBeTrue();
        innerInvoked.ShouldBeTrue();
    }

    [Fact]
    public async Task MetricsBehavior_WithUploadAdmission_EmitsAdmissionMetrics()
    {
        // Arrange
        using var meterFactory = new TestMeterFactory();
        using var recorder = new RecordingMetrics();
        using var coordinator = new BlobUploadAdmissionCoordinator(
            metricsService: new MetricsService(meterFactory));
        var admission = new UploadConcurrencyBlobStoreClientBehavior(
            new ScriptedBlobStoreClient
            {
                Upload = _ => Result<BlobInfo>.Success(new BlobInfo())
            },
            coordinator,
            new UploadConcurrencyBlobStoreClientBehaviorOptions(),
            storeName: "reports");
        var sut = new MetricsBlobStoreClientBehavior(
            admission,
            new MetricsService(meterFactory),
            "reports");

        // Act
        var result = await sut.UploadAsync(new BlobUpload
        {
            Key = new BlobKey("reports", "file.bin"),
            Content = new MemoryStream([1])
        });

        // Assert
        result.IsSuccess.ShouldBeTrue();
        recorder.CounterSum("bdk_blobstorage_upload_admissions").ShouldBe(1);
        recorder.HistogramCount("bdk_blobstorage_upload_admission_wait").ShouldBe(1);
        recorder.AllTagValues.ShouldNotContain("file.bin");
    }

    [Fact]
    public async Task MetricsBehavior_WithOverallTimeoutWhileQueued_EmitsTimeoutWithoutCallerCancellation()
    {
        // Arrange
        using var meterFactory = new TestMeterFactory();
        using var recorder = new RecordingMetrics();
        var timeProvider = new FakeTimeProvider();
        using var coordinator = new BlobUploadAdmissionCoordinator(timeProvider);
        var admissionOptions = new UploadConcurrencyBlobStoreClientBehaviorOptions
        {
            MaxConcurrentUploads = 1,
            MaxQueuedUploads = 1,
            QueueWaitTimeout = TimeSpan.FromMinutes(5)
        };

        await using var active = await coordinator.AcquireAsync(
            "reports",
            admissionOptions,
            CancellationToken.None);
        var innerAttempts = 0;
        var admission = new UploadConcurrencyBlobStoreClientBehavior(
            new ScriptedBlobStoreClient
            {
                Upload = _ =>
                {
                    innerAttempts++;
                    return Result<BlobInfo>.Success(new BlobInfo());
                }
            },
            coordinator,
            admissionOptions,
            storeName: "reports");
        var timeout = new TimeoutBlobStoreClientBehavior(
            admission,
            new TimeoutBlobStoreClientBehaviorOptions { Timeout = TimeSpan.FromMinutes(1) },
            timeProvider: timeProvider);
        var sut = new MetricsBlobStoreClientBehavior(timeout, new MetricsService(meterFactory), "reports");
        using var content = new MemoryStream([1]);

        // Act
        var operation = sut.UploadAsync(new BlobUpload
        {
            Key = new BlobKey("reports", "queued.bin"),
            Content = content
        });
        coordinator.GetSnapshots().Single().QueuedUploads.ShouldBe(1);
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        var result = await operation;

        // Assert
        result.HasError<BlobStoreTimeoutError>().ShouldBeTrue();
        innerAttempts.ShouldBe(0);
        recorder.CounterSum("bdk_blobstorage_timeouts").ShouldBe(1);
        recorder.CounterSum("bdk_blobstorage_upload_admission_cancellations").ShouldBe(0);
        coordinator.GetSnapshots().Single().QueuedUploads.ShouldBe(0);
    }

    [Fact]
    public async Task MetricsBehavior_WithQueuedCallerCancellation_EmitsCallerCancellationWithoutTimeout()
    {
        // Arrange
        using var meterFactory = new TestMeterFactory();
        using var recorder = new RecordingMetrics();
        using var coordinator = new BlobUploadAdmissionCoordinator();
        var admissionOptions = new UploadConcurrencyBlobStoreClientBehaviorOptions
        {
            MaxConcurrentUploads = 1,
            MaxQueuedUploads = 1,
            QueueWaitTimeout = TimeSpan.FromMinutes(5)
        };

        await using var active = await coordinator.AcquireAsync(
            "reports",
            admissionOptions,
            CancellationToken.None);
        var admission = new UploadConcurrencyBlobStoreClientBehavior(
            new ScriptedBlobStoreClient(),
            coordinator,
            admissionOptions,
            storeName: "reports");
        var sut = new MetricsBlobStoreClientBehavior(admission, new MetricsService(meterFactory), "reports");
        using var cancellation = new CancellationTokenSource();
        using var content = new MemoryStream([1]);

        // Act
        var operation = sut.UploadAsync(
            new BlobUpload
            {
                Key = new BlobKey("reports", "cancelled.bin"),
                Content = content
            },
            cancellation.Token);
        coordinator.GetSnapshots().Single().QueuedUploads.ShouldBe(1);
        await cancellation.CancelAsync();

        // Assert
        await operation.ShouldThrowAsync<OperationCanceledException>();
        recorder.CounterSum("bdk_blobstorage_upload_admission_cancellations").ShouldBe(1);
        recorder.CounterSum("bdk_blobstorage_timeouts").ShouldBe(0);
        coordinator.GetSnapshots().Single().QueuedUploads.ShouldBe(0);
    }

    [Fact]
    public async Task MetricsBehavior_WithRetryOutsideAdmission_ReleasesDuringBackoffAndRecordsEachAdmission()
    {
        // Arrange
        using var meterFactory = new TestMeterFactory();
        using var recorder = new RecordingMetrics();
        using var coordinator = new BlobUploadAdmissionCoordinator();
        var admissionOptions = new UploadConcurrencyBlobStoreClientBehaviorOptions
        {
            MaxConcurrentUploads = 1,
            MaxQueuedUploads = 0
        };

        var retryTracker = new RetryUploadTracker(coordinator);
        var admission = new UploadConcurrencyBlobStoreClientBehavior(
            new ScriptedBlobStoreClient
            {
                Upload = retryTracker.Upload
            },
            coordinator,
            admissionOptions,
            storeName: "reports");
        var timeProvider = new ManualTimeProvider();
        var retry = new RetryBlobStoreClientBehavior(
            admission,
            new RetryBlobStoreClientBehaviorOptions
            {
                Attempts = 2,
                Backoff = TimeSpan.FromMinutes(1)
            },
            "reports",
            timeProvider);
        var sut = new MetricsBlobStoreClientBehavior(retry, new MetricsService(meterFactory), "reports");
        using var content = new MemoryStream([1, 2, 3]);

        // Act
        var operation = sut.UploadAsync(new BlobUpload
        {
            Key = new BlobKey("reports", "retry.bin"),
            Content = content
        });
        await timeProvider.TimerCreated.Task;
        var activeDuringBackoff = coordinator.GetSnapshots().Single().ActiveUploads;
        timeProvider.FireTimers();
        var result = await operation;

        // Assert
        result.IsSuccess.ShouldBeTrue();
        retryTracker.Attempts.ShouldBe(2);
        retryTracker.ActiveUploads.ShouldBe([1, 1]);
        activeDuringBackoff.ShouldBe(0);
        coordinator.GetSnapshots().Single().ActiveUploads.ShouldBe(0);
        recorder.CounterSum("bdk_blobstorage_retries").ShouldBe(1);
        recorder.CounterSum("bdk_blobstorage_upload_admissions").ShouldBe(2);
        recorder.HistogramCount("bdk_blobstorage_upload_admission_wait").ShouldBe(2);
    }

    [Fact]
    public async Task RetryBehavior_WithTransientProviderFailure_RetriesUntilSuccess()
    {
        // Arrange
        var attempts = 0;
        var inner = new ScriptedBlobStoreClient
        {
            Exists = _ => ++attempts == 1
                ? Result<bool>.Failure(new BlobStoreProviderError("transient", isTransient: true))
                : Result<bool>.Success(true)
        };

        var sut = new RetryBlobStoreClientBehavior(
            inner,
            new RetryBlobStoreClientBehaviorOptions { Attempts = 2, Backoff = TimeSpan.Zero });

        // Act
        var result = await sut.ExistsAsync(new BlobKey("reports", "probe"));

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBeTrue();
        attempts.ShouldBe(2);
    }

    [Theory]
    [InlineData("permanent", 1)]
    [InlineData("transient", 3)]
    [InlineData("timeout", 3)]
    [InlineData("mixed", 1)]
    [InlineData("empty", 1)]
    public async Task RetryBehavior_WithDeleteFailure_RetriesOnlyWhenEveryErrorIsTransient(string kind, int expectedAttempts)
    {
        var transient = new BlobStoreProviderError("transient", isTransient: true);
        var permanent = new BlobStoreProviderError("permanent");
        var failure = kind switch
        {
            "permanent" => Result.Failure(permanent),
            "transient" => Result.Failure(transient),
            "timeout" => Result.Failure(new BlobStoreTimeoutError("delete", TimeSpan.FromSeconds(1))),
            "mixed" => Result.Failure(transient).WithError(permanent),
            _ => Result.Failure()
        };

        var attempts = 0;
        var inner = Substitute.For<IBlobStoreClient>();
        inner.DeleteAsync(Arg.Any<BlobKey>(), Arg.Any<BlobDeleteOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                attempts++;
                return Task.FromResult(failure);
            });
        var sut = new RetryBlobStoreClientBehavior(inner,
            new RetryBlobStoreClientBehaviorOptions { Attempts = 3, Backoff = TimeSpan.Zero });

        var result = await sut.DeleteAsync(new BlobKey("reports", "probe"));

        result.IsFailure.ShouldBeTrue();
        attempts.ShouldBe(expectedAttempts);
    }

    [Theory]
    [MemberData(nameof(NonRetryableErrors))]
    public async Task RetryBehavior_WithNonRetryableFailure_DoesNotRetry(IResultError error)
    {
        // Arrange
        var attempts = 0;
        var inner = new ScriptedBlobStoreClient
        {
            Exists = _ =>
            {
                attempts++;
                return Result<bool>.Failure(error);
            }
        };

        var sut = new RetryBlobStoreClientBehavior(
            inner,
            new RetryBlobStoreClientBehaviorOptions { Attempts = 3, Backoff = TimeSpan.Zero });

        // Act
        var result = await sut.ExistsAsync(new BlobKey("reports", "probe"));

        // Assert
        result.IsFailure.ShouldBeTrue();
        attempts.ShouldBe(1);
    }

    [Fact]
    public async Task RetryBehavior_WithSeekableUpload_RewindsBeforeRetry()
    {
        // Arrange
        var positions = new List<long>();
        var attempts = 0;
        var inner = new ScriptedBlobStoreClient
        {
            UploadHandlerAsync = async (upload, cancellationToken) =>
            {
                attempts++;
                positions.Add(upload.Content.Position);
                await upload.Content.CopyToAsync(Stream.Null, cancellationToken);
                return attempts == 1
                    ? Result<BlobInfo>.Failure(new BlobStoreProviderError("transient", isTransient: true))
                    : Result<BlobInfo>.Success(new BlobInfo { Key = upload.Key, Length = 3 });
            }
        };

        var sut = new RetryBlobStoreClientBehavior(
            inner,
            new RetryBlobStoreClientBehaviorOptions { Attempts = 2, Backoff = TimeSpan.Zero });

        // Act
        var result = await sut.UploadAsync(new BlobUpload
        {
            Key = new BlobKey("reports", "retry.bin"),
            Content = new MemoryStream([1, 2, 3])
        });

        // Assert
        result.IsSuccess.ShouldBeTrue();
        positions.ShouldBe([0, 0]);
    }

    [Fact]
    public async Task RetryBehavior_WithNonSeekableUpload_DoesNotRetryByDefault()
    {
        // Arrange
        var attempts = 0;
        var inner = new ScriptedBlobStoreClient
        {
            Upload = _ =>
            {
                attempts++;
                return Result<BlobInfo>.Failure(new BlobStoreProviderError("transient", isTransient: true));
            }
        };

        var sut = new RetryBlobStoreClientBehavior(
            inner,
            new RetryBlobStoreClientBehaviorOptions { Attempts = 3, Backoff = TimeSpan.Zero });

        // Act
        var result = await sut.UploadAsync(new BlobUpload
        {
            Key = new BlobKey("reports", "nonseekable.bin"),
            Content = new NonSeekableReadStream([1, 2, 3])
        });

        // Assert
        result.IsFailure.ShouldBeTrue();
        attempts.ShouldBe(1);
    }

    [Fact]
    public async Task TimeoutBehavior_WhenOperationExceedsTimeout_ReturnsTimeoutErrorAndCancelsLinkedToken()
    {
        // Arrange
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = false;
        var inner = new ScriptedBlobStoreClient
        {
            ExistsHandlerAsync = async (_, token) =>
            {
                started.TrySetResult();

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    cancellationObserved = true;
                    throw;
                }

                return Result<bool>.Success(true);
            }
        };

        var timeProvider = new FakeTimeProvider();
        var sut = new TimeoutBlobStoreClientBehavior(
            inner,
            new TimeoutBlobStoreClientBehaviorOptions { Timeout = TimeSpan.FromMilliseconds(20) },
            timeProvider: timeProvider);

        // Act
        var operation = sut.ExistsAsync(new BlobKey("reports", "slow"));
        await started.Task;
        timeProvider.Advance(TimeSpan.FromMilliseconds(20));
        var result = await operation;

        // Assert
        result.IsFailure.ShouldBeTrue();
        result.HasError<BlobStoreTimeoutError>().ShouldBeTrue();
        cancellationObserved.ShouldBeTrue();
    }

    [Fact]
    public async Task TimeoutBehavior_WithCallerCancellation_DoesNotMaskCancellation()
    {
        // Arrange
        var inner = new ScriptedBlobStoreClient
        {
            ExistsHandlerAsync = async (_, token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                return Result<bool>.Success(true);
            }
        };

        var sut = new TimeoutBlobStoreClientBehavior(
            inner,
            new TimeoutBlobStoreClientBehaviorOptions { Timeout = TimeSpan.FromSeconds(1) });
        using var cancellationTokenSource = new CancellationTokenSource();
        await cancellationTokenSource.CancelAsync();

        // Act
        var operation = sut.ExistsAsync(new BlobKey("reports", "slow"), cancellationTokenSource.Token);

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(operation);
    }

    [Fact]
    public async Task TimeoutBehavior_WhenCancellationRequiresCleanup_WaitsForOperationToQuiesce()
    {
        // Arrange
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupCompleted = false;
        var inner = new ScriptedBlobStoreClient
        {
            ExistsHandlerAsync = async (_, token) =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException)
                {
                    cancellationObserved.TrySetResult();
                    await releaseCleanup.Task;
                    cleanupCompleted = true;
                    throw;
                }

                return Result<bool>.Success(true);
            }
        };

        var sut = new TimeoutBlobStoreClientBehavior(
            inner,
            new TimeoutBlobStoreClientBehaviorOptions { Timeout = TimeSpan.FromMilliseconds(20) });

        // Act
        var operation = sut.ExistsAsync(new BlobKey("reports", "slow"));
        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var completedBeforeCleanup = operation.IsCompleted;
        releaseCleanup.TrySetResult();
        var result = await operation;

        // Assert
        completedBeforeCleanup.ShouldBeFalse();
        cleanupCompleted.ShouldBeTrue();
        result.HasError<BlobStoreTimeoutError>().ShouldBeTrue();
    }

    [Fact]
    public async Task TimeoutBehavior_WithFakeTimeProvider_UsesInjectedClock()
    {
        // Arrange
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new ScriptedBlobStoreClient
        {
            ExistsHandlerAsync = async (_, token) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Result<bool>.Success(true);
            }
        };

        var timeProvider = new FakeTimeProvider();
        var sut = new TimeoutBlobStoreClientBehavior(
            inner,
            new TimeoutBlobStoreClientBehaviorOptions { Timeout = TimeSpan.FromMinutes(1) },
            timeProvider: timeProvider);

        // Act
        var operation = sut.ExistsAsync(new BlobKey("reports", "slow"));
        await started.Task;
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        var result = await operation;

        // Assert
        result.HasError<BlobStoreTimeoutError>().ShouldBeTrue();
    }

    [Fact]
    public async Task TimeoutBehavior_WhenOperationWins_DisposesItsPendingTimer()
    {
        var completion = new TaskCompletionSource<Result<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new ScriptedBlobStoreClient { ExistsHandlerAsync = (_, _) => completion.Task };

        var clock = new CountingTimeProvider();
        var sut = new TimeoutBlobStoreClientBehavior(inner, timeProvider: clock);

        var pending = sut.ExistsAsync(new BlobKey("reports", "ready"));
        clock.PendingTimers.ShouldBe(1);
        completion.SetResult(Result<bool>.Success(true));

        (await pending).Value.ShouldBeTrue();
        clock.PendingTimers.ShouldBe(0);
    }

    [Fact]
    public async Task TimeoutBehavior_WhenOperationSucceedsAfterDeadline_ReturnsItsResult()
    {
        var clock = new CountingTimeProvider();
        var key = new BlobKey("reports", "late");
        var inner = new ScriptedBlobStoreClient
        {
            ExistsHandlerAsync = async (_, token) =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return Result<bool>.Success(true);
                }

                throw new InvalidOperationException("Expected the deadline to cancel the operation.");
            }
        };

        var timeout = TimeSpan.FromSeconds(1);
        var sut = new TimeoutBlobStoreClientBehavior(inner, new() { Timeout = timeout }, timeProvider: clock);

        var operation = sut.ExistsAsync(key);
        clock.Advance(timeout);

        (await operation).Value.ShouldBeTrue();
        clock.PendingTimers.ShouldBe(0);
    }

    [Fact]
    public async Task TimeoutBehavior_WhenDownloadSucceedsAfterCallerCancellation_DisposesIt()
    {
        var key = new BlobKey("reports", "late-download");
        var content = new MemoryStream([1]);
        var inner = Substitute.For<IBlobStoreClient>();
        inner.DownloadAsync(key, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var token = call.Arg<CancellationToken>();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return Result<BlobDownload>.Success(new() { Content = content });
            }

            throw new InvalidOperationException("Expected caller cancellation.");
        });
        var clock = new CountingTimeProvider();
        var sut = new TimeoutBlobStoreClientBehavior(inner, timeProvider: clock);
        using var caller = new CancellationTokenSource();

        var operation = sut.DownloadAsync(key, caller.Token);
        clock.PendingTimers.ShouldBe(1);
        await caller.CancelAsync();

        var exception = await Should.ThrowAsync<OperationCanceledException>(operation);
        exception.CancellationToken.ShouldBe(caller.Token);
        content.CanRead.ShouldBeFalse();
        clock.PendingTimers.ShouldBe(0);
    }

    private sealed class CountingTimeProvider : TimeProvider
    {
        private readonly FakeTimeProvider clock = new();
        private int pendingTimers;

        public int PendingTimers => Volatile.Read(ref this.pendingTimers);

        public void Advance(TimeSpan duration) => this.clock.Advance(duration);

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = this.clock.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref this.pendingTimers);
            return new CountingTimer(timer, this);
        }

        private sealed class CountingTimer(ITimer timer, CountingTimeProvider owner) : ITimer
        {
            private int disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);

            public void Dispose()
            {
                timer.Dispose();
                if (Interlocked.Exchange(ref this.disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner.pendingTimers);
                }
            }

            public ValueTask DisposeAsync()
            {
                this.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    public static IEnumerable<object[]> NonRetryableErrors()
    {
        yield return [new BlobStoreValidationError("invalid")];
        yield return [new BlobStoreNotFoundError(new BlobKey("reports", "missing"))];
        yield return [new BlobStoreConflictError("conflict")];
        yield return [new BlobStoreLeaseError("lease")];
        yield return [new BlobStoreSizeLimitExceededError(2, 1)];
        yield return [new BlobStoreIntegrityError("integrity")];
        yield return [new BlobStoreUploadOverloadedError("reports", 4, 16)];
        yield return [new BlobStoreUploadAdmissionTimeoutError("reports", TimeSpan.FromSeconds(30))];
        yield return [new BlobStoreQueryNotSupportedError("unsupported")];
        yield return [new BlobStoreQueryTooBroadError("too broad")];
        yield return [new OperationCancelledError()];
    }

    private static IBlobStoreProvider CreateProvider()
    {
        var provider = Substitute.For<IBlobStoreProvider>();
        provider.Capabilities.Returns(new BlobStoreProviderCapabilities
        {
            SupportsContinuationPaging = true,
            SupportsPrefixListing = true,
            SupportsFullContainerScan = true
        });

        return provider;
    }

    private sealed class RecordingBlobStoreClientBehavior(
        string behaviorName,
        string storeName,
        List<string> events,
        IBlobStoreClient inner)
        : BlobStoreClientBehaviorBase(inner, storeName)
    {
        protected override async Task<Result<T>> ExecuteAsync<T>(
            string operation,
            BlobStoreOperationContext context,
            Func<CancellationToken, Task<Result<T>>> next,
            CancellationToken cancellationToken)
        {
            events.Add($"{this.StoreName}:{behaviorName}:before:{operation}");
            var result = await next(cancellationToken);
            events.Add($"{this.StoreName}:{behaviorName}:after:{operation}");

            return result;
        }

        protected override async Task<Result> ExecuteAsync(
            string operation,
            BlobStoreOperationContext context,
            Func<CancellationToken, Task<Result>> next,
            CancellationToken cancellationToken)
        {
            events.Add($"{this.StoreName}:{behaviorName}:before:{operation}");
            var result = await next(cancellationToken);
            events.Add($"{this.StoreName}:{behaviorName}:after:{operation}");

            return result;
        }
    }

    private sealed class ScriptedBlobStoreClient : IBlobStoreClient
    {
        public Func<BlobUpload, Result<BlobInfo>> Upload { get; init; }

        public Func<BlobUpload, CancellationToken, Task<Result<BlobInfo>>> UploadHandlerAsync { get; init; }

        public Func<BlobKey, Result<bool>> Exists { get; init; }

        public Func<BlobKey, CancellationToken, Task<Result<bool>>> ExistsHandlerAsync { get; init; }

        public Func<BlobQuery, Result<BlobPage>> List { get; init; }

        public Func<BlobKey, Result<BlobDownload>> Download { get; init; }

        public Task<Result<BlobInfo>> UploadAsync(BlobUpload upload, CancellationToken cancellationToken = default) =>
            this.UploadHandlerAsync is not null
                ? this.UploadHandlerAsync(upload, cancellationToken)
                : Task.FromResult(this.Upload?.Invoke(upload) ?? Result<BlobInfo>.Success(new BlobInfo { Key = upload.Key }));

        public Task<Result<BlobDownload>> DownloadAsync(BlobKey key, CancellationToken cancellationToken = default) =>
            Task.FromResult(this.Download?.Invoke(key) ?? Result<BlobDownload>.Failure(new BlobStoreNotFoundError(key)));

        public Task<Result<BlobInfo>> GetPropertiesAsync(BlobKey key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BlobInfo>.Success(new BlobInfo { Key = key }));

        public Task<Result<BlobInfo>> UpdatePropertiesAsync(BlobPropertiesUpdate update, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<BlobInfo>.Success(new BlobInfo { Key = update.Key }));

        public Task<Result<bool>> ExistsAsync(BlobKey key, CancellationToken cancellationToken = default) =>
            this.ExistsHandlerAsync is not null
                ? this.ExistsHandlerAsync(key, cancellationToken)
                : Task.FromResult(this.Exists?.Invoke(key) ?? Result<bool>.Success(true));

        public Task<Result<BlobPage>> ListPageAsync(BlobQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(this.List?.Invoke(query) ?? Result<BlobPage>.Success(new BlobPage()));

        public Task<Result> DeleteAsync(
            BlobKey key,
            BlobDeleteOptions options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
    }

    private sealed class RetryUploadTracker(BlobUploadAdmissionCoordinator coordinator)
    {
        public int Attempts { get; private set; }

        public List<int> ActiveUploads { get; } = [];

        public Result<BlobInfo> Upload(BlobUpload upload)
        {
            this.Attempts++;
            this.ActiveUploads.Add(coordinator.GetSnapshots().Single().ActiveUploads);

            return this.Attempts == 1
                ? Result<BlobInfo>.Failure(new BlobStoreProviderError("transient", isTransient: true))
                : Result<BlobInfo>.Success(new BlobInfo
                {
                    Key = upload.Key,
                    Length = upload.Content.Length
                });
        }
    }

    private sealed class NonSeekableReadStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentBag<string> messages = [];

        public IReadOnlyCollection<string> Messages => this.messages;

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(this.messages);

        public void Dispose() { }
    }

    private sealed class RecordingLogger(ConcurrentBag<string> messages) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter)
        {
            messages.Add(formatter(state, exception));
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();

        public void Dispose() { }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly ConcurrentBag<ManualTimer> timers = [];

        public TaskCompletionSource TimerCreated { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(
            TimerCallback callback,
            object state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            this.timers.Add(timer);
            this.TimerCreated.TrySetResult();

            return timer;
        }

        public void FireTimers()
        {
            foreach (var timer in this.timers)
            {
                timer.Fire();
            }
        }

        private sealed class ManualTimer(
            TimerCallback callback,
            object state) : ITimer
        {
            private int disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period) =>
                Volatile.Read(ref this.disposed) == 0;

            public void Dispose() => Interlocked.Exchange(ref this.disposed, 1);

            public ValueTask DisposeAsync()
            {
                this.Dispose();
                return ValueTask.CompletedTask;
            }

            public void Fire()
            {
                if (Volatile.Read(ref this.disposed) == 0)
                {
                    callback(state);
                }
            }
        }
    }

    private sealed class RecordingMetrics : IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly ConcurrentDictionary<string, ConcurrentBag<long>> counters = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentBag<double>> histograms = new(StringComparer.Ordinal);
        private readonly ConcurrentBag<string> tagKeys = [];
        private readonly ConcurrentBag<string> tagValues = [];

        public RecordingMetrics()
        {
            this.listener.InstrumentPublished = (instrument, meterListener) =>
            {
                if (string.Equals(instrument.Meter.Name, Metrics.MeterName, StringComparison.Ordinal) &&
                    instrument.Name.StartsWith("bdk_blobstorage_", StringComparison.Ordinal))
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            };

            this.listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            {
                this.counters.GetOrAdd(instrument.Name, _ => []).Add(measurement);
                this.RecordTags(tags);
            });
            this.listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            {
                this.histograms.GetOrAdd(instrument.Name, _ => []).Add(measurement);
                this.RecordTags(tags);
            });
            this.listener.Start();
        }

        public IReadOnlyCollection<string> AllTagKeys => [.. this.tagKeys];

        public IReadOnlyCollection<string> AllTagValues => [.. this.tagValues];

        public long CounterSum(string series) =>
            this.counters.TryGetValue(series, out var values) ? values.Sum() : 0;

        public int HistogramCount(string series) =>
            this.histograms.TryGetValue(series, out var values) ? values.Count : 0;

        public IReadOnlyCollection<double> HistogramValues(string series) =>
            this.histograms.TryGetValue(series, out var values) ? [.. values] : [];

        public void Dispose() => this.listener.Dispose();

        private void RecordTags(ReadOnlySpan<KeyValuePair<string, object>> tags)
        {
            foreach (var tag in tags)
            {
                this.tagKeys.Add(tag.Key);
                this.tagValues.Add(tag.Value?.ToString() ?? string.Empty);
            }
        }
    }
}
