namespace BridgingIT.DevKit.Application.UnitTests.Notifications;

using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Common;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;
using Xunit;

/// <summary>Verifies notification transport, storage, and worker registrations.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~NotificationRegistrationTests</code></example>
public sealed class NotificationRegistrationTests
{
    /// <summary>Verifies that a single readiness entry reports the outbox and both transport outcomes.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AddTransport_InvalidConfiguration_IsolatesTransport</code></example>
    [Fact]
    public async Task AddTransport_InvalidConfiguration_IsolatesTransport()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddNotifications(builder.Configuration, notifications => notifications
            .AddTransport<PrintMessage, HealthyPrintTransport>("print", configure: options =>
                options.ValidateConfiguration = () => Result.Failure(new ValidationError("private provider details")))
            .AddEmail(email => email.WithFakeSmtpClientFallback("sender@example.com")));
        using var host = builder.Build();
        var sut = host.Services.GetRequiredService<HealthCheckService>();
        var report = await sut.CheckHealthAsync(registration => registration.Tags.Contains("notifications"));

        report.Entries.Keys.ShouldBe(["Notifications"]);
        var entry = report.Entries["Notifications"];
        entry.Tags.ShouldContain("ready");
        entry.Status.ShouldBe(HealthStatus.Degraded);
        entry.Data["outbox.status"].ShouldBe("Healthy");
        entry.Data["print"].ShouldBe("InvalidConfiguration");
        entry.Data["email"].ShouldBe("Healthy");

        await using var scope = host.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<INotificationService<PrintMessage>>();
        (await service.QueueAsync(new PrintMessage(Guid.NewGuid(), "Reservation"))).IsFailure.ShouldBeTrue();
        scope.ServiceProvider.GetService<HealthyPrintTransport>().ShouldBeNull();
    }

    /// <summary>Verifies SMTP configuration failures leave the host and valid transports available.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AddEmail_InvalidConfiguration_ReportsTransportHealth</code></example>
    [Theory]
    [InlineData(null, null, false, HealthStatus.Unhealthy)]
    [InlineData("smtp.example.com", "abc", true, HealthStatus.Degraded)]
    [InlineData("smtp.example.com", "0", true, HealthStatus.Degraded)]
    public async Task AddEmail_InvalidConfiguration_ReportsTransportHealth(
        string hostName, string port, bool addPrint, HealthStatus expected)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Notifications:Email:Smtp:Host"] = hostName,
            ["Notifications:Email:Smtp:Port"] = port
        }.Where(entry => entry.Value is not null));
        builder.Services.AddNotifications(builder.Configuration, notifications =>
        {
            notifications.AddEmail();
            if (addPrint) notifications.AddTransport<PrintMessage, HealthyPrintTransport>("print");
        });

        using var host = builder.Build();
        await host.StartAsync();
        try
        {
            var sut = host.Services.GetRequiredService<HealthCheckService>();
            var entry = (await sut.CheckHealthAsync(registration => registration.Name == "Notifications")).Entries["Notifications"];
            entry.Status.ShouldBe(expected);
            entry.Data["outbox.status"].ShouldBe("Healthy");
            entry.Data["email"].ShouldBe("InvalidConfiguration");
            if (addPrint)
            {
                entry.Data["print"].ShouldBe("Healthy");
                entry.Data["print.connection"].ShouldBe("Healthy");
            }

            await using var scope = host.Services.CreateAsyncScope();
            var email = scope.ServiceProvider.GetRequiredService<INotificationService<EmailMessage>>();
            var rejected = await email.QueueAsync(EmailMessage.Create().To("guest@example.com").TextBody("Ready").Build());
            rejected.IsFailure.ShouldBeTrue();
            if (addPrint)
            {
                var print = scope.ServiceProvider.GetRequiredService<INotificationService<PrintMessage>>();
                (await print.QueueAsync(new PrintMessage(Guid.NewGuid(), "Reservation"))).IsSuccess.ShouldBeTrue();
            }
        }
        finally
        {
            await host.StopAsync();
        }
    }

    /// <summary>Provides a printable transport with its own health check.</summary>
    /// <example><code>notifications.AddTransport&lt;PrintMessage, HealthyPrintTransport&gt;("print");</code></example>
    public sealed class HealthyPrintTransport : INotificationTransport<PrintMessage>, IHealthCheck
    {
        /// <inheritdoc />
        /// <example><code>await transport.SendAsync(message, context, cancellationToken);</code></example>
        public Task<NotificationDeliveryOutcome> SendAsync(
            PrintMessage message, NotificationDeliveryContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new NotificationDeliveryOutcome(NotificationTransportDisposition.Accepted));

        /// <inheritdoc />
        /// <example><code>await transport.CheckHealthAsync(context, cancellationToken);</code></example>
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(HealthCheckResult.Healthy(data: new Dictionary<string, object> { ["connection"] = HealthStatus.Healthy }));
    }

    /// <summary>Verifies the feature switch skips transport configuration and worker registration.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AddNotifications_Disabled_SkipsRegistration</code></example>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, false)]
    public void AddNotifications_Disabled_SkipsRegistration(bool configured, bool? enabled)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Notifications:Enabled"] = configured.ToString()
        }).Build();
        var services = new ServiceCollection();

        services.AddNotifications(configuration, notifications =>
        {
            if (enabled is { } value) notifications.Enabled(value);
            notifications.AddEmail();
        });

        using var sut = services.BuildServiceProvider();
        sut.GetRequiredService<NotificationFeatureOptions>().Enabled.ShouldBeFalse();
        sut.GetService<NotificationOutboxService>().ShouldBeNull();
        sut.GetService<INotificationService<EmailMessage>>().ShouldBeNull();
    }

    [Fact]
    public void AddNotifications_RejectsMultipleConfiguredStores()
    {
        var sut = new ServiceCollection();
        sut.AddSingleton(Substitute.For<INotificationOutboxStore>());
        sut.AddSingleton(Substitute.For<INotificationOutboxStore>());
        Should.Throw<InvalidOperationException>(() => sut.AddNotifications(null,
            builder => builder.AddTransport<PrintMessage, PrintTransport>("print")));
    }

    /// <summary>Verifies that a configured store replaces the in-memory registration in either order.</summary>
    /// <example><code>services.AddNotifications(configuration, notifications => notifications.WithOutbox&lt;CustomStore&gt;().AddEmail());</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddNotifications_ConfiguredStore_ReplacesMemoryFallback(bool memoryFirst)
    {
        var services = new ServiceCollection();
        var configured = Substitute.For<INotificationOutboxStore>();
        services.AddNotifications(null, builder =>
        {
            if (memoryFirst) builder.WithInMemoryOutbox();
            builder.Services.AddSingleton(configured);
            if (!memoryFirst) builder.WithInMemoryOutbox();
            builder.AddTransport<PrintMessage, PrintTransport>("print");
        });

        await using var sut = services.BuildServiceProvider();
        sut.GetServices<INotificationOutboxStore>().ShouldHaveSingleItem().ShouldBeSameAs(configured);
    }

    /// <summary>Verifies in-memory outbox overrides apply after the host configuration is bound.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AddNotifications_InMemoryOutbox_AppliesOverridesAfterBinding</code></example>
    [Fact]
    public void AddNotifications_InMemoryOutbox_AppliesOverridesAfterBinding()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Notifications:Enabled"] = "false",
            ["Notifications:Outbox:Interval"] = "00:00:20",
            ["Notifications:Outbox:BatchSize"] = "25"
        }).Build();
        var services = new ServiceCollection();
        services.AddNotifications(configuration, notifications => notifications
            .Enabled()
            .WithInMemoryOutbox(options => options.Interval = TimeSpan.FromSeconds(5))
            .AddTransport<PrintMessage, PrintTransport>("print"));

        using var sut = services.BuildServiceProvider();
        sut.GetRequiredService<INotificationOutboxStore>().ShouldBeOfType<InMemoryNotificationOutboxStore>();
        var policy = sut.GetRequiredService<NotificationOutboxPolicy>();
        policy.Interval.ShouldBe(TimeSpan.FromSeconds(5));
        policy.BatchSize.ShouldBe(25);
    }

    /// <summary>Verifies that fake SMTP fills missing settings and preserves configured relay and sender settings.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AddEmail_FakeFallback_UsesBoundSmtpSettings</code></example>
    [Theory]
    [InlineData(null, null, "localhost", "fallback@example.com", typeof(FakeSmtpClient))]
    [InlineData(" ", "desk@example.com", "localhost", "desk@example.com", typeof(FakeSmtpClient))]
    [InlineData("smtp.example.com", null, "smtp.example.com", null, typeof(SmtpClient))]
    [InlineData("smtp.example.com", "desk@example.com", "smtp.example.com", "desk@example.com", typeof(SmtpClient))]
    public void AddEmail_FakeFallback_UsesBoundSmtpSettings(
        string host, string sender, string expectedHost, string expectedSender, Type expectedClient)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Notifications:Email:Smtp:Host"] = host,
            ["Notifications:Email:Smtp:Port"] = "2525",
            ["Notifications:Email:Smtp:SenderAddress"] = sender
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNotifications(configuration, notifications => notifications
            .AddEmail(email => email.WithFakeSmtpClientFallback("fallback@example.com", "Service Desk")));

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        using var sut = scope.ServiceProvider.GetRequiredService<Func<ISmtpClient>>()();
        var settings = scope.ServiceProvider.GetRequiredService<SmtpSettings>();

        sut.GetType().ShouldBe(expectedClient);
        settings.Host.ShouldBe(expectedHost);
        settings.SenderAddress.ShouldBe(expectedSender);
        settings.Port.ShouldBe(2525);
    }

    [Fact]
    public void AddTransport_RejectsDuplicateKeysAndTypes()
    {
        var sut = new NotificationTypeRegistry();
        sut.Add<PrintMessage, PrintTransport>("print", 1);

        Should.Throw<InvalidOperationException>(() => sut.Add<PrintMessage, PrintTransport>("second", 1));
        Should.Throw<InvalidOperationException>(() => sut.Add<EmailMessage, SmtpNotificationTransport>("print", 2));
        sut.Get("print", 2).ShouldBeNull();
        sut.Get("print", 1).MessageType.ShouldBe(typeof(PrintMessage));
    }

    [Fact]
    public async Task QueueAsync_CommitsBeforeWakeupAndPreservesReceiptWhenWakeupThrows()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var store = Substitute.For<INotificationOutboxStore>();
        services.AddSingleton(store);
        var committed = false;
        store.AdmitAsync(Arg.Any<NotificationOutboxRecord>(), Arg.Any<NotificationPayload>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                committed = true;
                return Result<NotificationReceipt>.Success(new(call.Arg<NotificationOutboxRecord>().Id, DateTimeOffset.UtcNow));
            });

        services.AddNotifications(null, builder => builder.AddTransport<PrintMessage, PrintTransport>("print", configure: options =>
        {
            options.SafeSummary = message => message.Label;
            options.Prepare = (_, message) => string.IsNullOrEmpty(message.Label)
                ? Result.Failure(new ValidationError("A label is required."))
                : Result.Success();
        }));
        var wake = Substitute.For<INotificationOutboxWakeup>();
        wake.When(instance => instance.Wake()).Do(_ =>
        {
            committed.ShouldBeTrue();
            throw new InvalidOperationException();
        });
        services.AddSingleton(wake);

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationService<PrintMessage>>();
        var failed = await sut.QueueAsync(new PrintMessage(Guid.NewGuid(), ""));
        failed.Errors.ShouldContain(error => error is ValidationError);

        var id = Guid.NewGuid();
        var result = await sut.QueueAsync(new PrintMessage(id, "Label"));
        result.IsSuccess.ShouldBeTrue();
        result.Value.MessageId.ShouldBe(id);
        wake.Received(1).Wake();
        await store.Received(1).AdmitAsync(
            Arg.Is<NotificationOutboxRecord>(row => row.Id == id && row.Summary == "Label"),
            Arg.Any<NotificationPayload>(), Arg.Any<CancellationToken>());
    }

    public sealed record PrintMessage(Guid Id, string Label) : INotificationMessage;

    public sealed class PrintTransport : INotificationTransport<PrintMessage>
    {
        public Task<NotificationDeliveryOutcome> SendAsync(
            PrintMessage message, NotificationDeliveryContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Admission must not call the transport.");
    }
}
