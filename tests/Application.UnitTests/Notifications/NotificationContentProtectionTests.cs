namespace BridgingIT.DevKit.Application.UnitTests.Notifications;

using System.Text;
using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;

/// <summary>Verifies encryption through normal notification admission and hosted delivery.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~NotificationContentProtectionTests</code></example>
public sealed class NotificationContentProtectionTests
{
    /// <summary>Verifies that delivery and replay still work after rotation and that legacy content stays readable.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_RotatedKey_UsesOriginalKey</code></example>
    [Fact]
    public async Task QueueAsync_RotatedKey_UsesOriginalKey()
    {
        var oldKey = EncryptionHelper.GenerateAesKey();
        var newKey = EncryptionHelper.GenerateAesKey();
        var keys = new RotatingKeys(new DictionaryEncryptionKeyProvider("old", new Dictionary<string, byte[]> { ["old"] = oldKey }));
        using var host = CreateHost(keys);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationService<ProtectedMessage>>();
        var policy = host.Services.GetRequiredService<NotificationOutboxPolicy>();
        var store = host.Services.GetRequiredService<INotificationOutboxStore>();
        var legacy = new ProtectedMessage(Guid.NewGuid(), "Legacy body", [9]);
        var message = new ProtectedMessage(Guid.NewGuid(), "Private body", Encoding.UTF8.GetBytes("private attachment"));

        policy.EncryptContent = false;
        (await sut.QueueAsync(legacy, ct)).IsSuccess.ShouldBeTrue();
        policy.EncryptContent = true;
        var receipt = await sut.QueueAsync(message, ct);
        receipt.IsSuccess.ShouldBeTrue();
        var stored = await store.LoadPayloadAsync(message.Id, ct);
        Encoding.UTF8.GetString(stored.Data).ShouldNotContain(message.Body);
        stored.Parts.ShouldHaveSingleItem().SequenceEqual(message.Attachment).ShouldBeFalse();

        keys.Provider = new DictionaryEncryptionKeyProvider("new", new Dictionary<string, byte[]>
        {
            ["old"] = oldKey,
            ["new"] = newKey
        });
        (await sut.QueueAsync(message, ct)).Value.ShouldBe(receipt.Value);
        (await sut.QueueAsync(message with { Attachment = [0] }, ct)).Errors.ShouldContain(error => error is ConflictError);

        await host.StartAsync(ct);
        try
        {
            var delivered = host.Services.GetRequiredService<DeliveredMessages>();
            var first = await delivered.Messages.Reader.ReadAsync(ct);
            var second = await delivered.Messages.Reader.ReadAsync(ct);
            var received = new[] { first, second }.Single(item => item.Id == message.Id);
            received.Body.ShouldBe(message.Body);
            received.Attachment.ShouldBe(message.Attachment);
            new[] { first, second }.Single(item => item.Id == legacy.Id).Attachment.ShouldBe(legacy.Attachment);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Verifies that concurrent submissions using different active keys return the winning receipt.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_KeyRotatesDuringConcurrentAdmission_ReturnsWinningReceipt</code></example>
    [Fact]
    public async Task QueueAsync_KeyRotatesDuringConcurrentAdmission_ReturnsWinningReceipt()
    {
        var keySet = new Dictionary<string, byte[]>
        {
            ["old"] = EncryptionHelper.GenerateAesKey(),
            ["new"] = EncryptionHelper.GenerateAesKey()
        };
        var firstKeyRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keys = new RotatingKeys(new DictionaryEncryptionKeyProvider("old", keySet))
        {
            OnActiveKey = async (key, ct) =>
            {
                if (key.KeyId != "old") return;
                firstKeyRead.TrySetResult();
                await resumeFirstWrite.Task.WaitAsync(ct);
            }
        };
        using var host = CreateHost(keys);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationService<ProtectedMessage>>();
        var message = new ProtectedMessage(Guid.NewGuid(), "Private body", [1, 2, 3]);

        var first = sut.QueueAsync(message, ct);
        await firstKeyRead.Task.WaitAsync(ct);
        keys.Provider = new DictionaryEncryptionKeyProvider("new", keySet);
        var winner = await sut.QueueAsync(message, ct);
        resumeFirstWrite.SetResult();

        winner.IsSuccess.ShouldBeTrue();
        var replay = await first;
        replay.IsSuccess.ShouldBeTrue();
        replay.Value.ShouldBe(winner.Value);
    }

    /// <summary>Verifies that a missing or invalid read key prevents delivery without using a transport attempt.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~DeliveryAsync_UnusableKey_DoesNotStartTransport</code></example>
    [Theory]
    [InlineData(true, "encryption-key-unavailable", NotificationDeliveryState.Pending)]
    [InlineData(false, "encrypted-content-invalid", NotificationDeliveryState.Failed)]
    public async Task DeliveryAsync_UnusableKey_DoesNotStartTransport(
        bool missingKey, string category, NotificationDeliveryState expectedState)
    {
        var keys = new RotatingKeys(new DictionaryEncryptionKeyProvider("original",
            new Dictionary<string, byte[]> { ["original"] = EncryptionHelper.GenerateAesKey() }));
        using var host = CreateHost(keys);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationService<ProtectedMessage>>();
        var message = new ProtectedMessage(Guid.NewGuid(), "Private body", [1, 2, 3]);
        (await sut.QueueAsync(message, ct)).IsSuccess.ShouldBeTrue();

        var replacementId = missingKey ? "replacement" : "original";
        keys.Provider = new DictionaryEncryptionKeyProvider(replacementId,
            new Dictionary<string, byte[]> { [replacementId] = EncryptionHelper.GenerateAesKey() });

        await host.StartAsync(ct);
        try
        {
            var status = (await sut.GetStatusAsync(message.Id, ct)).Value;
            while (status.FailureCategory != category)
            {
                await Task.Delay(20, ct);
                status = (await sut.GetStatusAsync(message.Id, ct)).Value;
            }

            status.State.ShouldBe(expectedState);
            status.AttemptCount.ShouldBe(0);
            host.Services.GetRequiredService<DeliveredMessages>().Messages.Reader.TryRead(out _).ShouldBeFalse();
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Verifies that an uncooperative historical key lookup does not block the rest of the sweep.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~DeliveryAsync_StalledKeyLookup_ContinuesSweep</code></example>
    [Fact]
    public async Task DeliveryAsync_StalledKeyLookup_ContinuesSweep()
    {
        var lookupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLookup = new TaskCompletionSource<EncryptionKeyMaterial>(TaskCreationOptions.RunContinuationsAsynchronously);
        var keys = new RotatingKeys(new DictionaryEncryptionKeyProvider("active",
            new Dictionary<string, byte[]> { ["active"] = EncryptionHelper.GenerateAesKey() }))
        {
            OnHistoricalKey = () =>
            {
                lookupStarted.TrySetResult();
                return new ValueTask<EncryptionKeyMaterial>(releaseLookup.Task);
            }
        };
        using var host = CreateHost(keys);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationService<ProtectedMessage>>();
        var policy = host.Services.GetRequiredService<NotificationOutboxPolicy>();
        policy.AttemptTimeout = TimeSpan.FromMilliseconds(250);
        var blocked = new ProtectedMessage(Guid.Parse("00000000-0000-0000-0000-000000000001"), "Encrypted", [1]);
        var next = new ProtectedMessage(Guid.Parse("00000000-0000-0000-0000-000000000002"), "Unencrypted", [2]);
        (await sut.QueueAsync(blocked, ct)).IsSuccess.ShouldBeTrue();
        policy.EncryptContent = false;
        (await sut.QueueAsync(next, ct)).IsSuccess.ShouldBeTrue();

        await host.StartAsync(ct);
        try
        {
            await lookupStarted.Task.WaitAsync(ct);
            var delivered = host.Services.GetRequiredService<DeliveredMessages>();
            (await delivered.Messages.Reader.ReadAsync(ct)).Id.ShouldBe(next.Id);

            var status = (await sut.GetStatusAsync(blocked.Id, ct)).Value;
            status.State.ShouldBe(NotificationDeliveryState.Pending);
            status.FailureCategory.ShouldBe("encryption-key-unavailable");
            status.AttemptCount.ShouldBe(0);
        }
        finally
        {
            releaseLookup.TrySetResult(null);
            await host.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Verifies that encryption opt-in rejects admission when the write key is unavailable.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_MissingActiveKey_RejectsAdmission</code></example>
    [Fact]
    public async Task QueueAsync_MissingActiveKey_RejectsAdmission()
    {
        using var host = CreateHost(new RotatingKeys(null));
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationService<ProtectedMessage>>();
        var message = new ProtectedMessage(Guid.NewGuid(), "Private body", [1, 2, 3]);

        var result = await sut.QueueAsync(message);

        result.Errors.ShouldContain(error => error is NotificationError);
        var store = host.Services.GetRequiredService<INotificationOutboxStore>();
        (await store.FindAsync(message.Id, CancellationToken.None)).ShouldBeNull();
    }

    /// <summary>Verifies appsettings key rotation against notifications queued by an earlier host.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_ConfiguredKeys_EncryptsAndDelivers</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueueAsync_ConfiguredKeys_EncryptsAndDelivers(bool fluent)
    {
        var store = new InMemoryNotificationOutboxStore(TimeProvider.System);
        var config = new Dictionary<string, string>
        {
            ["Notifications:Outbox:EncryptContent"] = "false",
            ["Notifications:Encryption:Enabled"] = "true",
            ["Notifications:Encryption:ActiveKeyId"] = "previous",
            ["Notifications:Encryption:Keys:previous"] = Convert.ToBase64String(EncryptionHelper.GenerateAesKey())
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var original = new ProtectedMessage(Guid.NewGuid(), "Previous message", [1, 2]);
        NotificationReceipt receipt;
        using (var before = CreateRotationHost())
        {
            await using var oldScope = before.Services.CreateAsyncScope();
            var writer = oldScope.ServiceProvider.GetRequiredService<INotificationService<ProtectedMessage>>();
            receipt = (await writer.QueueAsync(original, ct)).Value;
        }

        config["Notifications:Encryption:ActiveKeyId"] = "current";
        config["Notifications:Encryption:Keys:current"] = Convert.ToBase64String(EncryptionHelper.GenerateAesKey());
        using var host = CreateRotationHost();
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationService<ProtectedMessage>>();
        (await sut.QueueAsync(original, ct)).Value.ShouldBe(receipt);
        var message = new ProtectedMessage(Guid.NewGuid(), "Private body", [1, 2, 3]);
        (await sut.QueueAsync(message, ct)).IsSuccess.ShouldBeTrue();

        var payload = await store.LoadPayloadAsync(message.Id, ct);
        Encoding.UTF8.GetString(payload.Data).ShouldNotContain(message.Body);
        payload.Data.AsSpan(3, "current".Length).ToArray().ShouldBe("current"u8.ToArray());

        await host.StartAsync(ct);
        try
        {
            var delivered = host.Services.GetRequiredService<DeliveredMessages>();
            var first = await delivered.Messages.Reader.ReadAsync(ct);
            var second = await delivered.Messages.Reader.ReadAsync(ct);
            var received = new[] { first, second };
            received.Single(item => item.Id == original.Id).Attachment.ShouldBe(original.Attachment);
            received.Single(item => item.Id == message.Id).Attachment.ShouldBe(message.Attachment);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }

        IHost CreateRotationHost()
        {
            if (!fluent) return CreateHost(null, config, store);

            var hostKeys = new DictionaryEncryptionKeyProvider("other-feature",
                new Dictionary<string, byte[]> { ["other-feature"] = EncryptionHelper.GenerateAesKey() });
            var featureKeys = new Dictionary<string, byte[]>
            {
                ["previous"] = Convert.FromBase64String(config["Notifications:Encryption:Keys:previous"])
            };
            var activeId = config["Notifications:Encryption:ActiveKeyId"];
            if (activeId == "current") featureKeys["current"] = Convert.FromBase64String(config["Notifications:Encryption:Keys:current"]);
            var hostConfiguration = new Dictionary<string, string>(config) { ["Notifications:Encryption:Enabled"] = "false" };
            return CreateHost(hostKeys, hostConfiguration, store, notifications => notifications.WithEncryption(true, activeId, featureKeys));
        }
    }

    /// <summary>Verifies that a disabled setting overrides the outbox flag without requiring configured keys.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_EncryptionDisabled_StoresPlaintext</code></example>
    [Fact]
    public async Task QueueAsync_EncryptionDisabled_StoresPlaintext()
    {
        using var host = CreateHost(null, new Dictionary<string, string>
        {
            ["Notifications:Outbox:EncryptContent"] = "true",
            ["Notifications:Encryption:Enabled"] = "false"
        });
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationService<ProtectedMessage>>();
        var message = new ProtectedMessage(Guid.NewGuid(), "Message body", [1]);

        (await sut.QueueAsync(message)).IsSuccess.ShouldBeTrue();

        var store = host.Services.GetRequiredService<INotificationOutboxStore>();
        var payload = await store.LoadPayloadAsync(message.Id, CancellationToken.None);
        Encoding.UTF8.GetString(payload.Data).ShouldContain(message.Body);
    }

    private static IHost CreateHost(
        IEncryptionKeyProvider keys, Dictionary<string, string> configuration = null, INotificationOutboxStore store = null,
        Action<NotificationsBuilder> configure = null)
    {
        var builder = Host.CreateApplicationBuilder();
        if (configuration is not null) builder.Configuration.AddInMemoryCollection(configuration);
        if (keys is not null) builder.Services.AddSingleton(keys);
        if (store is not null) builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<DeliveredMessages>();
        builder.Services.AddNotifications(builder.Configuration, notifications =>
        {
            configure?.Invoke(notifications);
            notifications.WithInMemoryOutbox(options =>
                {
                    if (configuration is null) options.EncryptContent = true;
                })
                .AddTransport<ProtectedMessage, CaptureTransport>("protected", configure: options =>
                {
                    options.ExtractBinaryParts = message =>
                    {
                        var attachment = message.Attachment;
                        message.Attachment = null;
                        return [attachment];
                    };
                    options.RestoreBinaryParts = (message, parts) => message.Attachment = parts[0];
                });
        });
        return builder.Build();
    }

    private sealed class RotatingKeys(IEncryptionKeyProvider provider) : IEncryptionKeyProvider
    {
        public IEncryptionKeyProvider Provider { get; set; } = provider;

        public Func<EncryptionKeyMaterial, CancellationToken, Task> OnActiveKey { get; init; }

        public Func<ValueTask<EncryptionKeyMaterial>> OnHistoricalKey { get; init; }

        public async ValueTask<EncryptionKeyMaterial> GetActiveKeyAsync(CancellationToken cancellationToken)
        {
            var key = this.Provider is null ? null : await this.Provider.GetActiveKeyAsync(cancellationToken);
            if (this.OnActiveKey is not null) await this.OnActiveKey(key, cancellationToken);
            return key;
        }

        public ValueTask<EncryptionKeyMaterial> GetKeyAsync(string keyId, CancellationToken cancellationToken) =>
            this.OnHistoricalKey?.Invoke() ?? this.Provider?.GetKeyAsync(keyId, cancellationToken) ??
                ValueTask.FromResult<EncryptionKeyMaterial>(null);
    }

    /// <summary>Represents a notification with one detached binary part.</summary>
    /// <example><code>var message = new ProtectedMessage(id, "Private body", [1]);</code></example>
    public sealed record ProtectedMessage(Guid Id, string Body, byte[] Attachment) : INotificationMessage
    {
        /// <summary>Gets or sets the binary attachment extracted by the registration.</summary>
        /// <example><code>message.Attachment = [1];</code></example>
        public byte[] Attachment { get; set; } = Attachment;
    }

    /// <summary>Collects notifications passed to the test transport.</summary>
    /// <example><code>var message = await delivered.Messages.Reader.ReadAsync(cancellationToken);</code></example>
    public sealed class DeliveredMessages
    {
        /// <summary>Gets the channel used to capture deliveries.</summary>
        /// <example><code>delivered.Messages.Reader.TryRead(out var message);</code></example>
        public System.Threading.Channels.Channel<ProtectedMessage> Messages { get; } =
            System.Threading.Channels.Channel.CreateUnbounded<ProtectedMessage>();
    }

    /// <summary>Records the fully reassembled notification passed to delivery.</summary>
    /// <example><code>notifications.AddTransport&lt;ProtectedMessage, CaptureTransport&gt;("protected");</code></example>
    public sealed class CaptureTransport(DeliveredMessages delivered) : INotificationTransport<ProtectedMessage>
    {
        /// <inheritdoc />
        /// <example><code>await transport.SendAsync(message, context, cancellationToken);</code></example>
        public async Task<NotificationDeliveryOutcome> SendAsync(
            ProtectedMessage message, NotificationDeliveryContext context, CancellationToken cancellationToken)
        {
            await delivered.Messages.Writer.WriteAsync(message, cancellationToken);
            return new(NotificationTransportDisposition.Accepted);
        }
    }
}
