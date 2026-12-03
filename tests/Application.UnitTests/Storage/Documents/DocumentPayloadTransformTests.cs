// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Storage.Documents;

using System.Security.Cryptography;
using Application.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies Document Storage transforms and their configuration.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DocumentPayloadTransformTests</code></example>
public sealed class DocumentPayloadTransformTests
{
    [Fact]
    public async Task CompressionAndEncryption_RoundTripThroughVersionedEnvelope()
    {
        var provider = new InMemoryDocumentStoreProvider();
        var keys = new DictionaryEncryptionKeyProvider("key-1", new Dictionary<string, byte[]>
        {
            ["key-1"] = RandomNumberGenerator.GetBytes(32)
        });
        var client = new DocumentStoreClient<PersonStub>(provider, transforms:
        [
            new CompressionDocumentPayloadTransform(),
            new EncryptionDocumentPayloadTransform(keys)
        ]);
        var key = new DocumentKey("people", Guid.NewGuid().ToString("N"));

        var write = await client.UpsertAsync(key, new() { Name = new string('A', 1000) });
        var stored = await provider.GetAsync(DocumentTypeIdentity.For<PersonStub>(), key, DateTimeOffset.UtcNow);
        var read = await client.GetAsync(key);

        write.IsSuccess.ShouldBeTrue();
        stored.IsSuccess.ShouldBeTrue();
        stored.Value.TransformMetadata.Get<string>("bdk_transform_envelope").ShouldStartWith(ContentTransformEnvelopeCodec.Prefix);
        stored.Value.Content.AsSpan().IndexOf(new byte[] { (byte)'A', (byte)'A', (byte)'A', (byte)'A' }).ShouldBe(-1);
        read.Value.Value.Name.ShouldBe(new string('A', 1000));
    }

    [Fact]
    public async Task Encryption_WhenHistoricalKeyIsMissing_ReturnsSerializationFailure()
    {
        var provider = new InMemoryDocumentStoreProvider();
        var keyBytes = RandomNumberGenerator.GetBytes(32);
        var writer = new DocumentStoreClient<PersonStub>(provider, transforms:
        [
            new EncryptionDocumentPayloadTransform(new DictionaryEncryptionKeyProvider("old", new Dictionary<string, byte[]> { ["old"] = keyBytes }))
        ]);
        var key = new DocumentKey("people", Guid.NewGuid().ToString("N"));
        await writer.UpsertAsync(key, new() { Name = "Ada" });
        var reader = new DocumentStoreClient<PersonStub>(provider, transforms:
        [
            new EncryptionDocumentPayloadTransform(new DictionaryEncryptionKeyProvider("new", new Dictionary<string, byte[]> { ["new"] = RandomNumberGenerator.GetBytes(32) }))
        ]);

        var result = await reader.GetAsync(key);

        result.Errors.ShouldContain(error => error is DocumentStoreSerializationError);
    }

    [Fact]
    public async Task GetAsync_WhenReverseTransformIsCanceled_PreservesCancellation()
    {
        var provider = new InMemoryDocumentStoreProvider();
        var transform = new CancelingReadTransform();
        var client = new DocumentStoreClient<PersonStub>(provider, transforms: [transform]);
        var key = new DocumentKey("people", Guid.NewGuid().ToString("N"));
        await client.UpsertAsync(key, new() { Name = "Ada" });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => client.GetAsync(key, cancellation.Token));
    }

    /// <summary>Verifies rotation and the write switch with appsettings keys and a shared document provider.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EncryptionTransform_ConfiguredRotation</code></example>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task EncryptionTransform_ConfiguredRotation_PreservesHistoricalReads(bool enabled, bool fluent)
    {
        var provider = new InMemoryDocumentStoreProvider();
        var oldKey = new DocumentKey("people", "old");
        var newKey = new DocumentKey("people", "new");
        var oldSecret = Convert.ToBase64String(EncryptionHelper.GenerateAesKey());
        var newSecret = Convert.ToBase64String(EncryptionHelper.GenerateAesKey());
        using var before = CreateServices("old", true);
        var writer = before.GetRequiredService<IDocumentStoreClient<PersonStub>>();
        (await writer.UpsertAsync(oldKey, new() { Name = "Ada" })).IsSuccess.ShouldBeTrue();

        using var after = CreateServices("new", enabled);
        var sut = after.GetRequiredService<IDocumentStoreClient<PersonStub>>();
        (await sut.GetAsync(oldKey)).Value.Value.Name.ShouldBe("Ada");
        (await sut.UpsertAsync(newKey, new() { Name = "Grace" })).IsSuccess.ShouldBeTrue();
        (await sut.GetAsync(newKey)).Value.Value.Name.ShouldBe("Grace");

        var raw = await provider.GetAsync(DocumentTypeIdentity.For<PersonStub>(), newKey, DateTimeOffset.UtcNow);
        var envelope = ContentTransformEnvelopeCodec.Decode(raw.Value.TransformMetadata.Get<string>("bdk_transform_envelope"));
        var encryption = envelope.Transforms.SingleOrDefault(transform => transform.Id == EncryptionHelper.AesCbcPkcs7Algorithm);
        (encryption?.Properties.Get<string>("bdk_encryption_key_id")).ShouldBe(enabled ? "new" : null);

        ServiceProvider CreateServices(string activeKeyId, bool encryptWrites)
        {
            var settings = new Dictionary<string, string>
            {
                ["DocumentStorage:Encryption:Enabled"] = (fluent ? !encryptWrites : encryptWrites).ToString(),
                ["DocumentStorage:Encryption:ActiveKeyId"] = activeKeyId,
                ["DocumentStorage:Encryption:Keys:old"] = oldSecret
            };
            if (activeKeyId == "new") settings["DocumentStorage:Encryption:Keys:new"] = newSecret;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var services = new ServiceCollection();
            var storage = services.AddDocumentStorage(configuration: configuration);
            storage.WithCompressionTransform<PersonStub>();
            if (fluent)
            {
                services.AddSingleton<IEncryptionKeyProvider>(new DictionaryEncryptionKeyProvider(
                    "other-feature", new Dictionary<string, byte[]> { ["other-feature"] = EncryptionHelper.GenerateAesKey() }));
                var keys = new Dictionary<string, byte[]> { ["old"] = Convert.FromBase64String(oldSecret) };
                if (activeKeyId == "new") keys["new"] = Convert.FromBase64String(newSecret);
                storage.WithEncryptionTransform<PersonStub>(encryptWrites, activeKeyId, keys);
            }
            else
            {
                storage.WithEncryptionTransform<PersonStub>();
            }

            storage.WithProvider<PersonStub>(_ => provider);
            return services.BuildServiceProvider();
        }
    }

    public sealed class PersonStub
    {
        public string Name { get; set; }
    }

    private sealed class CancelingReadTransform : IDocumentPayloadTransform
    {
        public string Identifier => "cancel-test";
        public ValueTask<byte[]> WriteAsync(byte[] content, PropertyBag metadata, CancellationToken cancellationToken = default) => ValueTask.FromResult(content.ToArray());
        public ValueTask<byte[]> ReadAsync(byte[] content, PropertyBag metadata, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(content.ToArray());
        }
    }
}
