// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

using Application.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

/// <summary>Verifies shared registrations and independent feature settings.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageUsageRegistrationTests</code></example>
public sealed class StorageUsageRegistrationTests
{
    /// <summary>Verifies registration repeated features shares cache and independent workers.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Registration_RepeatedFeatures_SharesCacheAndIndependentWorkers</code></example>
    [Fact]
    public void Registration_RepeatedFeatures_SharesCacheAndIndependentWorkers()
    {
        var collection = new ServiceCollection();
        collection.AddSingleton(Substitute.For<Microsoft.Extensions.Hosting.IHostApplicationLifetime>());
        collection.AddDocumentStorage().WithUsageCollection(options => options.Enabled(false));
        collection.AddBlobStorage();
        collection.AddBlobStorage();
        using var services = collection.BuildServiceProvider();
        services.GetRequiredService<IStorageUsageSnapshotService>().ShouldBeSameAs(services.GetRequiredService<StorageUsageSnapshotService>());
        services.GetServices<StorageUsageCollectionCoordinator>().Count().ShouldBe(1);
        services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<BlobStorageUsageCollectionService>().Count().ShouldBe(1);
        services.GetRequiredService<DocumentStorageOptions>().UsageCollection.Enabled.ShouldBeFalse();
        services.GetRequiredService<BlobStorageOptions>().UsageCollection.Enabled.ShouldBeTrue();
    }
}
