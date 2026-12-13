// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using Application.Storage;
using Infrastructure.Azure;
using Testcontainers.Azurite;

/// <summary>Verifies current-format scalar size metadata against available cloud emulators.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageSizeProviderProofTests</code></example>
public sealed class StorageSizeProviderProofTests
{
    /// <summary>Exercises both Azure document encodings and blob transform provenance on real service responses.</summary>
    /// <example><code>await suite.AzureMetadata_TransformsAndProperties_PreserveScalarLengths();</code></example>
    [Fact]
    public async Task AzureMetadata_TransformsAndProperties_PreserveScalarLengths()
    {
        await using var container = new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:latest").Build();
        await container.StartAsync();
        var connection = container.GetConnectionString();
        foreach (var mode in new[] { "plain", "compression", "encryption", "combined" })
        {
            await Shared.Storage.StorageSizeMetadataContractTests.VerifyDocumentAsync(new AzureBlobDocumentStoreProvider(null, connection), mode);
            await Shared.Storage.StorageSizeMetadataContractTests.VerifyDocumentAsync(new AzureTableDocumentStoreProvider(null, connection), mode);
        }

        foreach (var mode in new[] { "plain", "compression", "encryption", "combined", "reverse" })
        {
            await Shared.Storage.StorageSizeMetadataContractTests.VerifyBlobAsync(new AzureBlobStoreProvider(new global::Azure.Storage.Blobs.BlobServiceClient(connection)), mode);
        }
    }
}
