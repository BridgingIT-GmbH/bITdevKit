namespace BridgingIT.DevKit.Application.UnitTests.Notifications;

using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

/// <summary>Verifies the process-local notification outbox and hosted delivery.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~InMemoryNotificationOutboxStoreTests</code></example>
public sealed class InMemoryNotificationOutboxStoreTests
{
    /// <summary>Verifies that store records and payloads are detached from callers.</summary>
    /// <example><code>await sut.AdmitAsync(row, payload, cancellationToken);</code></example>
    [Fact]
    public async Task Store_AdmissionAndReads_IsolateMetadataAndPayload()
    {
        var clock = new FakeTimeProvider();
        var sut = new InMemoryNotificationOutboxStore(clock);
        var ct = CancellationToken.None;
        var id = Guid.NewGuid();
        var row = NewRow(id);
        var payload = new NotificationPayload([1], [[2]]);

        var first = await sut.AdmitAsync(row, payload, ct);
        row.State = NotificationDeliveryState.Accepted;
        payload.Data[0] = 4;
        payload.Parts[0][0] = 5;
        (await sut.FindAsync(id, ct)).State = NotificationDeliveryState.Failed;
        var loaded = await sut.LoadPayloadAsync(id, ct);
        loaded.Data[0] = 6;
        loaded.Parts[0][0] = 7;

        var duplicate = await sut.AdmitAsync(NewRow(id), payload, ct);
        var conflicting = NewRow(id);
        conflicting.Fingerprint = "different";
        var conflict = await sut.AdmitAsync(conflicting, payload, ct);

        first.IsSuccess.ShouldBeTrue();
        duplicate.Value.ShouldBe(first.Value);
        conflict.Errors.ShouldContain(error => error is ConflictError);
        (await sut.FindAsync(id, ct)).State.ShouldBe(NotificationDeliveryState.Pending);
        var stored = await sut.LoadPayloadAsync(id, ct);
        stored.Data.ShouldBe([1]);
        stored.Parts.ShouldHaveSingleItem().ShouldBe([2]);
    }

    /// <summary>Verifies conditional claim ownership, recovery, and payload removal.</summary>
    /// <example><code>await sut.TryWriteAsync(row, revision, leaseToken, cancellationToken);</code></example>
    [Fact]
    public async Task Store_LeaseExpirationAndRetention_RequireCurrentOwnership()
    {
        var clock = new FakeTimeProvider();
        var sut = new InMemoryNotificationOutboxStore(clock);
        var ct = CancellationToken.None;
        var id = Guid.NewGuid();
        var now = clock.GetUtcNow();
        var row = NewRow(id);
        row.NextAttemptAt = now.AddSeconds(1);
        await sut.AdmitAsync(row, new NotificationPayload([1], [[2]]), ct);
        (await sut.SelectDueAsync(["email:1"], 10, ct)).ShouldBeEmpty();
        clock.Advance(TimeSpan.FromSeconds(1));

        var claimed = (await sut.SelectDueAsync(["email:1"], 10, ct)).ShouldHaveSingleItem();
        var stale = await sut.FindAsync(id, ct);
        var token = Guid.NewGuid();
        claimed.State = NotificationDeliveryState.Leased;
        claimed.LeaseToken = token;
        claimed.LeaseExpiresAt = clock.GetUtcNow().AddSeconds(2);
        (await sut.TryWriteAsync(claimed, claimed.Revision, null, ct)).ShouldBeTrue();
        (await sut.TryWriteAsync(stale, stale.Revision, null, ct)).ShouldBeFalse();
        (await sut.TryWriteAsync(claimed, claimed.Revision, Guid.NewGuid(), ct)).ShouldBeFalse();

        clock.Advance(TimeSpan.FromSeconds(2));
        (await sut.TryWriteAsync(claimed, claimed.Revision, token, ct)).ShouldBeFalse();
        var expired = (await sut.SelectMaintenanceAsync(NotificationMaintenanceKind.Recover, clock.GetUtcNow(), 10, ct,
            ["email:1"])).ShouldHaveSingleItem();
        NotificationOutboxOperations.Finish(expired, NotificationDeliveryState.Accepted, clock.GetUtcNow());
        (await sut.TryWriteAsync(expired, expired.Revision, null, ct)).ShouldBeTrue();
        var operations = new NotificationOutboxOperations(sut);
        (await operations.ArchiveAsync(id, ct)).IsSuccess.ShouldBeTrue();
        (await sut.SearchAsync(new(Archived: true), ct)).ShouldHaveSingleItem().Id.ShouldBe(id);
        (await operations.PurgeAsync(id, ct)).IsSuccess.ShouldBeTrue();
        (await sut.FindAsync(id, ct)).ShouldBeNull();
        (await sut.LoadPayloadAsync(id, ct)).ShouldBeNull();
    }

    /// <summary>Verifies that a host can admit and deliver email with fake SMTP and an in-memory outbox.</summary>
    /// <example><code>notifications.WithInMemoryOutbox().AddEmail(email => email.WithFakeSmtpClient());</code></example>
    [Fact]
    public async Task AddNotifications_DefaultOutbox_ProcessesEmailAcrossScopes()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddNotifications(builder.Configuration, notifications => notifications
            .AddEmail(email => email.WithFakeSmtpClient().WithSmtpSettings(settings =>
                settings.Sender("Reservations", "sender@example.com"))));
        using var host = builder.Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var id = Guid.NewGuid();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<INotificationService<EmailMessage>>();
            var queued = await service.QueueAsync(EmailMessage.Create().Id(id).To("guest@example.com").TextBody("Ready").Build(), ct);
            queued.IsSuccess.ShouldBeTrue();
        }

        await host.StartAsync(ct);
        try
        {
            await using var scope = host.Services.CreateAsyncScope();
            var sut = scope.ServiceProvider.GetRequiredService<INotificationService<EmailMessage>>();
            var status = await sut.GetStatusAsync(id, ct);
            while (status.Value.State != NotificationDeliveryState.Accepted)
            {
                await Task.Delay(20, ct);
                status = await sut.GetStatusAsync(id, ct);
            }

            status.Value.AttemptCount.ShouldBe(1);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private static NotificationOutboxRecord NewRow(Guid id) =>
        new() { Id = id, TypeKey = "email", DeliveryKey = "email:1", Fingerprint = "email", Revision = Guid.NewGuid() };

    /// <summary>Verifies queued admissions cannot wake the worker before its startup delay has elapsed.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_DuringStartupDelay_WaitsForFirstSweep</code></example>
    [Fact]
    public async Task QueueAsync_DuringStartupDelay_WaitsForFirstSweep()
    {
        var delay = TimeSpan.FromMinutes(1);
        var clock = new StartupClock(delay);
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddNotifications(builder.Configuration, notifications => notifications
            .WithInMemoryOutbox(options =>
            {
                options.Immediate = true;
                options.StartupDelay = delay;
            })
            .AddEmail(email => email.WithFakeSmtpClientFallback("sender@example.com")));
        using var host = builder.Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        await host.StartAsync(ct);
        try
        {
            await clock.WaitForDelayAsync(ct);
            await using var scope = host.Services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<INotificationService<EmailMessage>>();
            var sut = host.Services.GetRequiredService<NotificationOutboxService>();
            var id = Guid.NewGuid();
            (await service.QueueAsync(EmailMessage.Create().Id(id).To("guest@example.com").TextBody("Ready").Build(), ct))
                .IsSuccess.ShouldBeTrue();

            var worker = sut.GetStatus();
            worker.QueueDepth.ShouldBe(0);
            worker.ActiveWorkCount.ShouldBe(0);
            worker.LastWorkFinishedAt.ShouldBeNull();
            (await service.GetStatusAsync(id, ct)).Value.State.ShouldBe(NotificationDeliveryState.Pending);

            clock.Advance();
            while ((await service.GetStatusAsync(id, ct)).Value.State != NotificationDeliveryState.Accepted)
                await Task.Delay(20, ct);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private sealed class StartupClock(TimeSpan delay) : TimeProvider
    {
        private readonly FakeTimeProvider clock = new();
        private readonly TaskCompletionSource delayStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override DateTimeOffset GetUtcNow() => this.clock.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = this.clock.CreateTimer(callback, state, dueTime, period);
            if (dueTime == delay) this.delayStarted.TrySetResult();
            return timer;
        }

        public Task WaitForDelayAsync(CancellationToken cancellationToken) => this.delayStarted.Task.WaitAsync(cancellationToken);

        public void Advance() => this.clock.Advance(delay);
    }
}
