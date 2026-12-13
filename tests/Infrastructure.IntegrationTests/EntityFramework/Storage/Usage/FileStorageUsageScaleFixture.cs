// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using System.Text;
using Application.Storage;
using Infrastructure.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static StorageUsageProofScope;

/// <summary>Seeds mixed text/binary files, independent directory rows, long paths, and unregistered locations reproducibly.</summary>
/// <example><code>await FileStorageUsageScaleFixture.SeedAsync(proof, 1000000, true);</code></example>
public static class FileStorageUsageScaleFixture
{
    /// <summary>Gets the deterministic regular or rare stored location name.</summary>
    /// <example><code>var location = FileStorageUsageScaleFixture.Location(2048);</code></example>
    public static string Location(int index) => index < 1100 ? "rare-" + index : (index % 8) switch { 0 => "invoices", 1 => "media", var value => "location-" + value };

    /// <summary>Gets a deterministic file path with an optional wide metadata layout.</summary>
    /// <example><code>var path = FileStorageUsageScaleFixture.PathFor(2048, false);</code></example>
    public static string PathFor(int index, bool heavy) => Folder(index, heavy) + "/item-" + index + ".bin";

    /// <summary>Creates fresh tables and seeds actual file-byte lengths without running production collection scans.</summary>
    /// <example><code>await FileStorageUsageScaleFixture.SeedAsync(proof, 10000, false);</code></example>
    public static async Task SeedAsync(StorageUsageProofScope proof, int count, bool heavy)
    {
        await using var scope = proof.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<UsageContext>();
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        if (proof.Engine == "sqlserver") await context.Database.ExecuteSqlRawAsync("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;");
        var random = new Random(StorageUsageScaleFixture.Seed);
        var bodies = new Dictionary<(int Size, bool Repeated), byte[]>();
        foreach (var size in new[] { 128, 1024, 8192, 65536 })
        {
            bodies[(size, true)] = Encoding.UTF8.GetBytes(new string('a', size));
            bodies[(size, false)] = Enumerable.Range(0, size).Select(_ => (byte)random.Next(32, 127)).ToArray();
        }

        var textBodies = bodies.ToDictionary(pair => pair.Key, pair => Encoding.UTF8.GetString(pair.Value));
        var locations = Enumerable.Range(1100, 8).ToDictionary(index => index % 8, Location);
        var folderPrefix = heavy ? new string('p', 450) : "folder";
        var emptyPathHash = PathHash(string.Empty);
        var folderIndex = -1;
        var parent = string.Empty;
        var parentHash = emptyPathHash;
        var seen = new HashSet<(string Location, string Path)>();
        await context.Database.OpenConnectionAsync();
        for (var offset = 0; offset < count; offset += 2000)
        {
            var files = new List<FileStorageFileEntity>(2000);
            var contents = new List<FileStorageFileContentEntity>(2000);
            var directories = new List<FileStorageDirectoryEntity>();
            for (var index = offset; index < Math.Min(offset + 2000, count); index++)
            {
                var location = index < 1100 ? Location(index) : locations[index % 8];
                if (folderIndex != index / 100)
                {
                    folderIndex = index / 100;
                    parent = folderPrefix + "-" + folderIndex;
                    parentHash = PathHash(parent);
                }

                var name = "item-" + index + ".bin";
                var path = parent + "/" + name;
                var percentile = index % 100;
                var size = heavy ? 1024 : percentile < 70 ? 128 : percentile < 90 ? 1024 : percentile < 99 ? 8192 : 65536;
                var bodyKey = (size, (index / 100) % 2 == 0);
                var body = bodies[bodyKey];
                var id = Guid.NewGuid();
                files.Add(new() { Id = id, LocationName = location, NormalizedPath = path, NormalizedPathHash = PathHash(path), ParentPath = parent, ParentPathHash = parentHash, Name = name, Length = body.LongLength, ContentType = ContentType.BIN, ConcurrencyVersion = Guid.NewGuid() });
                contents.Add(new() { FileId = id, ContentBinary = index % 2 == 0 ? body : null, ContentText = index % 2 == 0 ? null : textBodies[bodyKey], TextEncodingName = index % 2 == 0 ? null : "utf-8" });
                for (var directoryIndex = 0; directoryIndex < 2; directoryIndex++)
                {
                    var directory = directoryIndex == 0 ? string.Empty : parent;
                    if (!seen.Add((location, directory))) continue;
                    directories.Add(new() { Id = Guid.NewGuid(), LocationName = location, NormalizedPath = directory, NormalizedPathHash = directoryIndex == 0 ? emptyPathHash : parentHash, ParentPath = directory.Length == 0 ? null : string.Empty, ParentPathHash = directory.Length == 0 ? null : emptyPathHash, Name = directory, IsExplicit = index % 2 == 0 && directory.Length > 0 });
                }
            }

            await using var transaction = await context.Database.BeginTransactionAsync();
            await StorageUsageScaleFixture.InsertAsync(context, directories, proof.Engine);
            await StorageUsageScaleFixture.InsertAsync(context, files, proof.Engine);
            await StorageUsageScaleFixture.InsertAsync(context, contents, proof.Engine);
            await transaction.CommitAsync();
        }

        if (proof.Engine == "postgres") await context.Database.ExecuteSqlRawAsync("ANALYZE");
        else await context.Database.ExecuteSqlRawAsync("UPDATE STATISTICS usage_proof.[Files]; UPDATE STATISTICS usage_proof.[FileContents]; UPDATE STATISTICS usage_proof.[Directories];");
    }

    private static string PathHash(string path) => HashHelper.ComputeSha256(path.ToUpperInvariant()).ToLowerInvariant();

    private static string Folder(int index, bool heavy) => (heavy ? new string('p', 450) : "folder") + "-" + index / 100;
}
