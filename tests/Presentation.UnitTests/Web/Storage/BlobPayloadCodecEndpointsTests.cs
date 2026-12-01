// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.UnitTests.Web;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BridgingIT.DevKit.Application.Storage;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using BridgingIT.DevKit.Presentation.Web.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using BlobDashboardEndpoints = BridgingIT.DevKit.Presentation.Web.Storage.Blobs.Dashboard.DashboardEndpoints;

/// <summary>Verifies versioned blob codecs through the storage HTTP routes.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~BlobPayloadCodecEndpointsTests</code></example>
public sealed class BlobPayloadCodecEndpointsTests
{
    private const string Api = "/_bdk/api/storage/blobs";
    private const string Csv = "label,value\r\n\"a,b\né\",42\r\n";
    private static readonly BlobKey CsvKey = new("data", "measurements.csv");

    /// <summary>Reads a typed rewrite through the service and content route when the public properties still reference the old version.</summary>
    /// <example><code>await tests.DownloadAsync_WithInProcessTypedOverwrite_UsesPrivateCodecVersion();</code></example>
    [Fact]
    public async Task DownloadAsync_WithInProcessTypedOverwrite_UsesPrivateCodecVersion()
    {
        await using var app = await StartAsync(writerVersion: 2, useUploadAdmission: true);
        using var scope = app.Services.CreateScope();
        using var sut = app.GetTestClient();
        var client = scope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>().CreateClient("reports");
        var payloads = scope.ServiceProvider.GetRequiredService<BlobPayloadService>();
        var value = Encoding.UTF8.GetBytes(Csv);
        using var encodedV1 = new MemoryStream(new byte[] { 1 }.Concat(value).ToArray());
        var legacy = await client.UploadAsync(new BlobUpload
        {
            Key = CsvKey,
            Content = encodedV1,
            ContentType = ContentType.BIN,
            Properties = new PropertyBag { ["codec_id"] = "measurements-bytes", ["codec_version"] = 1 }
        });
        legacy.IsSuccess.ShouldBeTrue();
        (await payloads.DownloadValueAsync<byte[]>(client, CsvKey)).Value.ShouldBe(value);

        var uploaded = await payloads.UploadValueAsync(client, CsvKey, value, "measurements", ifMatchETag: legacy.Value.ETag);
        uploaded.IsSuccess.ShouldBeTrue();
        uploaded.Value.Properties.Get<int>("codec_version").ShouldBe(1);

        (await payloads.DownloadValueAsync<byte[]>(client, CsvKey)).Value.ShouldBe(value);
        using var response = await sut.GetAsync(ContentUrl(CsvKey.Name));

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType.MediaType.ShouldBe("text/csv");
        (await response.Content.ReadAsByteArrayAsync()).ShouldBe(value);
    }

    /// <summary>Verifies that public copies of the private marker keys cannot select an HTTP representation.</summary>
    /// <example><code>await tests.DownloadAsync_WithPublicCodecProperties_ReturnsOrdinaryContent();</code></example>
    [Fact]
    public async Task DownloadAsync_WithPublicCodecProperties_ReturnsOrdinaryContent()
    {
        await using var app = await StartAsync();
        using var sut = app.GetTestClient();
        var encoded = new byte[] { 1 }.Concat(Encoding.UTF8.GetBytes(Csv)).ToArray();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Api}/reports/blobs?container=data&name={CsvKey.Name}")
        {
            Content = new ByteArrayContent(encoded)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.TryAddWithoutValidation("X-Storage-Properties",
            """{"codec_id":"measurements-bytes","codec_version":1,"bdk_payload_type":"measurements","bdk_payload_codec_id":"measurements-bytes","bdk_payload_codec_version":1}""")
            .ShouldBeTrue();
        using var created = await sut.SendAsync(request);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());

        using var response = await sut.GetAsync(ContentUrl(CsvKey.Name));

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType.MediaType.ShouldBe("application/octet-stream");
        (await response.Content.ReadAsByteArrayAsync()).ShouldBe(encoded);
    }

    [Fact]
    public async Task DownloadAsync_WithTypedCsv_ReturnsOriginalCsvOnEveryRoute()
    {
        await using var app = await StartAsync();
        using var sut = app.GetTestClient();
        using var created = await UploadAsync(sut, HttpMethod.Post, CsvKey.Name, Csv, "text/csv", "&payloadType=MEASUREMENTS");
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());

        using var scope = app.Services.CreateScope();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>().CreateClient("reports");
        var payloads = scope.ServiceProvider.GetRequiredService<BlobPayloadService>();
        var decoded = await payloads.DownloadValueAsync<byte[]>(blobs, CsvKey);
        decoded.IsSuccess.ShouldBeTrue();
        decoded.Value.ShouldBe(Encoding.UTF8.GetBytes(Csv));
        await using var stored = (await blobs.DownloadAsync(CsvKey)).Value;
        using var encoded = new MemoryStream();
        await stored.Content.CopyToAsync(encoded);
        encoded.ToArray().ShouldBe(new byte[] { 1 }.Concat(Encoding.UTF8.GetBytes(Csv)).ToArray());
        var permalink = await blobs.GetPermalinkAsync(CsvKey);
        permalink.IsSuccess.ShouldBeTrue();

        var dashboard = new DashboardEndpointsOptionsBuilder().AllowAnonymous().Build();
        foreach (var route in new[]
        {
            ContentUrl(CsvKey.Name),
            $"{dashboard.GroupPath}/storage/blobs/download?store=reports&container=data&name={CsvKey.Name}",
            StoragePermalinkRoutes.Download(permalink.Value.Id)
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, route);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await sut.SendAsync(request);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            response.Content.Headers.ContentType.MediaType.ShouldBe("text/csv");
            response.Content.Headers.ContentDisposition.FileNameStar.ShouldBe(CsvKey.Name);
            (await response.Content.ReadAsByteArrayAsync()).ShouldBe(Encoding.UTF8.GetBytes(Csv));
            if (route == ContentUrl(CsvKey.Name))
                response.Headers.ETag.ShouldBe(created.Headers.ETag);
        }

        using var preview = await sut.GetAsync($"{dashboard.GroupPath}/storage/blobs/preview?store=reports&container=data&name={CsvKey.Name}");
        preview.StatusCode.ShouldBe(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task UploadAsync_WithTypedJson_EncodesAndPreservesMetadataAcrossUpdates()
    {
        await using var app = await StartAsync();
        using var sut = app.GetTestClient();
        const string name = "series.json";
        const string json = """{ "values": [3, 5] }""";
        using var created = await UploadAsync(sut, HttpMethod.Post, name, json, "application/json", "&payloadType=timeseries");
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());

        using var scope = app.Services.CreateScope();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>().CreateClient("reports");
        await using var stored = (await blobs.DownloadAsync(new BlobKey("data", name))).Value;
        stored.Content.ReadByte().ShouldBe(2);

        using var duplicate = await UploadAsync(sut, HttpMethod.Post, name, json, "application/json", "&payloadType=timeseries");
        duplicate.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        using var updated = await UploadAsync(sut, HttpMethod.Put, name, """{"values":[8,13]}""", "application/json",
            "&payloadType=timeseries", created.Headers.ETag);
        updated.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var stale = await UploadAsync(sut, HttpMethod.Put, name, json, "application/json", "&payloadType=timeseries", created.Headers.ETag);
        stale.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        using var patch = JsonContent.Create(new { container = "data", name, properties = new { codec_id = "unrelated", codec_version = 99 } });
        using var patched = await sut.PatchAsync($"{Api}/reports/blobs/properties", patch);
        patched.StatusCode.ShouldBe(HttpStatusCode.OK);
        var payloads = scope.ServiceProvider.GetRequiredService<BlobPayloadService>();
        var key = new BlobKey("data", name);
        var decoded = await payloads.DownloadValueAsync<TimeSeries>(blobs, key);
        decoded.Value.Values.ShouldBe([8, 13]);
        (await blobs.DownloadObjectAsync<TimeSeries>(key)).Value.Value.Values.ShouldBe([8, 13]);
        using var downloaded = await sut.GetAsync(ContentUrl(name));
        downloaded.Content.Headers.ContentType.MediaType.ShouldBe("application/json");
        (await downloaded.Content.ReadFromJsonAsync<TimeSeries>()).Values.ShouldBe([8, 13]);
        downloaded.Headers.ETag.ShouldBe(patched.Headers.ETag);

        using var ordinary = await UploadAsync(sut, HttpMethod.Put, name, "raw", "text/plain", "", patched.Headers.ETag);
        ordinary.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var raw = await sut.GetAsync(ContentUrl(name));
        raw.Content.Headers.ContentType.MediaType.ShouldBe("text/plain");
        (await raw.Content.ReadAsStringAsync()).ShouldBe("raw");
    }

    [Theory]
    [InlineData("&payloadType=", "text/csv", "hello", HttpStatusCode.BadRequest)]
    [InlineData("&payloadType=other", "text/csv", "hello", HttpStatusCode.BadRequest)]
    [InlineData("&payloadType=measurements&payloadType=measurements", "text/csv", "hello", HttpStatusCode.BadRequest)]
    [InlineData("&payloadType=measurements", "application/json", "hello", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("&payloadType=measurements", null, "hello", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("&payloadType=timeseries", "application/json", "{", HttpStatusCode.BadRequest)]
    public async Task UploadAsync_WithInvalidTypedRequest_PreservesBlob(string query, string mediaType, string body, HttpStatusCode expected)
    {
        await using var app = await StartAsync();
        using var sut = app.GetTestClient();
        using var original = await UploadAsync(sut, HttpMethod.Post, CsvKey.Name, "original", "text/plain", "");

        using var rejected = await UploadAsync(sut, HttpMethod.Put, CsvKey.Name, body, mediaType, query, original.Headers.ETag);
        rejected.StatusCode.ShouldBe(expected, await rejected.Content.ReadAsStringAsync());
        using var preserved = await sut.GetAsync(ContentUrl(CsvKey.Name));
        preserved.Headers.ETag.ShouldBe(original.Headers.ETag);
        (await preserved.Content.ReadAsStringAsync()).ShouldBe("original");
    }

    [Fact]
    public async Task UploadAsync_WithOversizedInputOrEncodedOutput_Returns413BeforeWrite()
    {
        await using var app = await StartAsync(maximum: 8, archiveMaximum: 9);
        using var sut = app.GetTestClient();
        using var within = await UploadAsync(sut, HttpMethod.Post, "valid.csv", "1234567", "text/csv", "&payloadType=measurements");
        within.StatusCode.ShouldBe(HttpStatusCode.Created);

        using var expanded = await UploadAsync(sut, HttpMethod.Post, CsvKey.Name, "12345678", "text/csv", "&payloadType=measurements");
        expanded.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);

        using var archived = await UploadAsync(sut, HttpMethod.Post, CsvKey.Name, "12345678", "text/csv", "&payloadType=measurements", store: "archive");
        archived.StatusCode.ShouldBe(HttpStatusCode.Created);
        using var archiveRead = await sut.GetAsync(ContentUrl(CsvKey.Name, "archive"));
        (await archiveRead.Content.ReadAsStringAsync()).ShouldBe("12345678");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Api}/reports/blobs?container=data&name=measurements.csv&payloadType=measurements")
        {
            Content = new StreamContent(new ForwardOnlyReadStream(new MemoryStream("123456789"u8.ToArray())))
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        request.Content.Headers.ContentLength.ShouldBeNull();
        using var overflow = await sut.SendAsync(request);
        overflow.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        using var missing = await sut.GetAsync(ContentUrl(CsvKey.Name));
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task UploadAsync_WithFullAdmission_RejectsBeforeReadingAndUsesOneSlotWhenAccepted()
    {
        await using var app = await StartAsync(useUploadAdmission: true);
        using var sut = app.GetTestClient();
        var coordinator = app.Services.GetRequiredService<IBlobUploadAdmissionCoordinator>();
        var options = new UploadConcurrencyBlobStoreClientBehaviorOptions { MaxConcurrentUploads = 1, MaxQueuedUploads = 0 };
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(Csv));

        await using (var held = await coordinator.AcquireAsync("reports", options, CancellationToken.None))
        {
            held.IsAcquired.ShouldBeTrue();
            var rejected = await app.GetTestServer().SendAsync(context =>
            {
                context.Request.Method = "POST";
                context.Request.Path = $"{Api}/reports/blobs";
                context.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString("?container=data&name=measurements.csv&payloadType=measurements");
                context.Request.ContentType = "text/csv";
                context.Request.Body = body;
            });

            rejected.Response.StatusCode.ShouldBe(500);
            using var problem = new StreamReader(rejected.Response.Body);
            (await problem.ReadToEndAsync()).ShouldContain("bounded queue is full");
            body.Position.ShouldBe(0);
        }

        using var accepted = await UploadAsync(sut, HttpMethod.Post, CsvKey.Name, Csv, "text/csv", "&payloadType=measurements");
        accepted.StatusCode.ShouldBe(HttpStatusCode.Created, await accepted.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DownloadAsync_WithOldVersion_UsesExactReaderOrReturnsProblem()
    {
        await using var original = await StartAsync();
        using var sut = original.GetTestClient();
        using var created = await UploadAsync(sut, HttpMethod.Post, CsvKey.Name, Csv, "text/csv", "&payloadType=measurements");
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        using var sourceScope = original.Services.CreateScope();
        var source = sourceScope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>().CreateClient("reports");

        await using var upgraded = await StartAsync(writerVersion: 2);
        using var upgradedScope = upgraded.Services.CreateScope();
        using var upgradedHttp = upgraded.GetTestClient();
        var upgradedFactory = upgradedScope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>();
        var upgradedBlobs = upgradedFactory.CreateClient("reports");
        var archive = upgradedFactory.CreateClient("archive");
        var payloads = upgradedScope.ServiceProvider.GetRequiredService<BlobPayloadService>();
        (await source.CopyToAsync(CsvKey, upgradedBlobs, CsvKey)).IsSuccess.ShouldBeTrue();
        (await upgradedBlobs.MoveToAsync(CsvKey, archive, CsvKey)).IsSuccess.ShouldBeTrue();
        (await payloads.DownloadValueAsync<byte[]>(archive, CsvKey)).Value.ShouldBe(Encoding.UTF8.GetBytes(Csv));

        using var old = await upgradedHttp.GetAsync(ContentUrl(CsvKey.Name, "archive"));
        old.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await old.Content.ReadAsStringAsync()).ShouldBe(Csv);
        using var archived = await UploadAsync(upgradedHttp, HttpMethod.Post, "new.csv", Csv, "text/csv", "&payloadType=measurements", store: "archive");
        archived.StatusCode.ShouldBe(HttpStatusCode.Created);
        using var writtenV2 = await UploadAsync(upgradedHttp, HttpMethod.Post, "v2.csv", Csv, "text/csv", "&payloadType=measurements");
        writtenV2.StatusCode.ShouldBe(HttpStatusCode.Created);
        using var readV2 = await upgradedHttp.GetAsync(ContentUrl("v2.csv"));
        (await readV2.Content.ReadAsStringAsync()).ShouldBe(Csv);

        await using var missingReader = await StartAsync(writerVersion: 2, readV1: false);
        using var missingScope = missingReader.Services.CreateScope();
        var missingBlobs = missingScope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>().CreateClient("reports");
        (await source.CopyToAsync(CsvKey, missingBlobs, CsvKey)).IsSuccess.ShouldBeTrue();
        using var missingHttp = missingReader.GetTestClient();
        using var failed = await missingHttp.GetAsync(ContentUrl(CsvKey.Name));
        failed.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        failed.Content.Headers.ContentDisposition.ShouldBeNull();
        failed.Content.Headers.ContentType.MediaType.ShouldBe("application/problem+json");
    }

    [Fact]
    public async Task DownloadAsync_WithOversizedDecodedRepresentation_ReturnsProblemBeforeAttachment()
    {
        await using var app = await StartAsync(archiveMaximum: 10);
        using var sut = app.GetTestClient();
        const string name = "series.json";
        using var created = await UploadAsync(sut, HttpMethod.Post, name, """{"values":[8,13]}""", "application/json", "&payloadType=timeseries");
        created.StatusCode.ShouldBe(HttpStatusCode.Created);

        using var scope = app.Services.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>();
        var source = factory.CreateClient("reports");
        var archive = factory.CreateClient("archive");
        var key = new BlobKey("data", name);
        (await source.CopyToAsync(key, archive, key)).IsSuccess.ShouldBeTrue();

        using var response = await sut.GetAsync(ContentUrl(name, "archive"));
        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentDisposition.ShouldBeNull();
        response.Content.Headers.ContentType.MediaType.ShouldBe("application/problem+json");
    }

    private static string ContentUrl(string name, string store = "reports") => $"{Api}/{store}/content?container=data&name={name}";

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, HttpMethod method, string name, string body,
        string mediaType, string query, EntityTagHeaderValue etag = null, string store = "reports")
    {
        using var request = new HttpRequestMessage(method, $"{Api}/{store}/blobs?container=data&name={name}{query}")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body))
        };
        if (mediaType is not null)
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        if (etag is not null)
            request.Headers.IfMatch.Add(etag);
        return await client.SendAsync(request);
    }

    private static async Task<WebApplication> StartAsync(int writerVersion = 1, bool readV1 = true, long maximum = 1024, long archiveMaximum = 1024, bool useUploadAdmission = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var dashboard = new DashboardEndpointsOptionsBuilder().AllowAnonymous().Build();
        builder.Services.AddSingleton(dashboard);
        builder.Services.AddValueCodecs(codecs =>
        {
            if (readV1)
                codecs.WithCodec(new CsvCodec(1), isDefault: writerVersion == 1);
            codecs.WithCodec(new CsvCodec(2), isDefault: writerVersion == 2);
            codecs.WithCodec(new TimeSeriesCodec(), isDefault: true);
        });
        builder.Services.AddStoragePermalinks().UseInMemory().AddDownloadEndpoints();
        var storage = builder.Services.AddBlobStorage(options => options
                .WithPayloadType<byte[], CsvRepresentation>("measurements")
                .WithPayloadType<TimeSeries, JsonRepresentation>("timeseries"))
            .WithInMemoryClient("reports", options => options.MaxBlobSize = maximum)
            .WithInMemoryClient("archive", options => options.MaxBlobSize = archiveMaximum)
            .WithPermalinks("reports")
            .AddMaintenanceEndpoints(options => options.AllowAnonymous())
            .AddReadEndpoints(options => options.AllowAnonymous());

        if (useUploadAdmission)
        {
            storage.WithCompressionBehavior()
                .WithUploadConcurrencyBehavior(options =>
                {
                    options.MaxConcurrentUploads = 1;
                    options.MaxQueuedUploads = 0;
                });
        }

        var app = builder.Build();
        app.MapEndpoints();
        new BlobDashboardEndpoints(dashboard).Map(app);
        await app.StartAsync();
        return app;
    }

    /// <summary>Represents sample values in the time-series test contract.</summary>
    /// <param name="Values">The recorded measurement values.</param>
    /// <example><code>var series = new TimeSeries([3, 5]);</code></example>
    public sealed record TimeSeries(int[] Values);

    /// <summary>Reads and writes the time-series JSON test representation.</summary>
    /// <example><code>services.AddBlobStorage(options => options.WithPayloadType&lt;TimeSeries, JsonRepresentation&gt;("timeseries"));</code></example>
    public sealed class JsonRepresentation : IBlobPayloadRepresentation<TimeSeries>
    {
        private static readonly JsonSerializerOptions Options = JsonSerializerOptions.Web;

        /// <inheritdoc />
        public string MediaType => "application/json";

        /// <inheritdoc />
        public async ValueTask<Result<TimeSeries>> ReadAsync(Stream source, string charset, CancellationToken cancellationToken)
        {
            if (charset is not null && !string.Equals(charset, "utf-8", StringComparison.OrdinalIgnoreCase))
                return Result<TimeSeries>.Failure("Expected UTF-8 JSON.");

            try
            {
                var value = await JsonSerializer.DeserializeAsync<TimeSeries>(source, Options, cancellationToken);
                return value?.Values is { Length: > 0 and <= 100 }
                    ? Result<TimeSeries>.Success(value)
                    : Result<TimeSeries>.Failure("Invalid time series.");
            }
            catch (JsonException)
            {
                return Result<TimeSeries>.Failure("Invalid time series JSON.");
            }
        }

        /// <inheritdoc />
        public async ValueTask<Result> WriteAsync(TimeSeries value, Stream destination, CancellationToken cancellationToken)
        {
            await JsonSerializer.SerializeAsync(destination, value, Options, cancellationToken);
            return Result.Success();
        }
    }

    /// <summary>Round-trips CSV bytes in the measurements test representation.</summary>
    /// <example><code>services.AddBlobStorage(options => options.WithPayloadType&lt;byte[], CsvRepresentation&gt;("measurements"));</code></example>
    public sealed class CsvRepresentation : IBlobPayloadRepresentation<byte[]>
    {
        /// <inheritdoc />
        public string MediaType => "text/csv";

        /// <inheritdoc />
        public async ValueTask<Result<byte[]>> ReadAsync(Stream source, string charset, CancellationToken cancellationToken)
        {
            if (charset is not null && !string.Equals(charset, "utf-8", StringComparison.OrdinalIgnoreCase))
                return Result<byte[]>.Failure("Expected UTF-8 CSV.");
            using var buffer = new MemoryStream();
            await source.CopyToAsync(buffer, cancellationToken);
            return Result<byte[]>.Success(buffer.ToArray());
        }

        /// <inheritdoc />
        public async ValueTask<Result> WriteAsync(byte[] value, Stream destination, CancellationToken cancellationToken)
        {
            await destination.WriteAsync(value, cancellationToken);
            return Result.Success();
        }
    }

    private sealed class CsvCodec(int version) : IValueCodec<byte[]>
    {
        public string FormatId => "measurements-bytes";

        public int FormatVersion => version;

        public ValueCodecCapabilities Capabilities => ValueCodecCapabilities.ForwardOnly with { CanWriteForwardOnly = false };

        public async ValueTask<Result> EncodeAsync(byte[] value, Stream destination, CancellationToken cancellationToken = default)
        {
            destination.Position = 1;
            await destination.WriteAsync(value, cancellationToken);
            destination.Position = 0;
            destination.WriteByte((byte)version);
            return Result.Success();
        }

        public async ValueTask<Result<byte[]>> DecodeAsync(Stream source, CancellationToken cancellationToken = default)
        {
            if (source.ReadByte() != version)
                return Result<byte[]>.Failure("Incorrect codec version.");
            using var buffer = new MemoryStream();
            await source.CopyToAsync(buffer, cancellationToken);
            return Result<byte[]>.Success(buffer.ToArray());
        }
    }

    private sealed class TimeSeriesCodec : IValueCodec<TimeSeries>
    {
        public string FormatId => "timeseries-samples";

        public int FormatVersion => 1;

        public ValueCodecCapabilities Capabilities => ValueCodecCapabilities.ForwardOnly;

        public async ValueTask<Result> EncodeAsync(TimeSeries value, Stream destination, CancellationToken cancellationToken = default)
        {
            await destination.WriteAsync(new[] { checked((byte)value.Values.Length) }, cancellationToken);
            using var writer = new BinaryWriter(destination, Encoding.UTF8, leaveOpen: true);
            foreach (var point in value.Values)
                writer.Write(point);
            return Result.Success();
        }

        public ValueTask<Result<TimeSeries>> DecodeAsync(Stream source, CancellationToken cancellationToken = default)
        {
            using var reader = new BinaryReader(source, Encoding.UTF8, leaveOpen: true);
            var count = reader.ReadByte();
            if (count is 0 or > 100)
                return ValueTask.FromResult(Result<TimeSeries>.Failure("Invalid sample count."));
            var values = new int[count];
            for (var index = 0; index < count; index++)
                values[index] = reader.ReadInt32();
            return ValueTask.FromResult(Result<TimeSeries>.Success(new(values)));
        }
    }
}
