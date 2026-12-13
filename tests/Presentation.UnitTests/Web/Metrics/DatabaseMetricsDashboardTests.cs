// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Metrics;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

/// <summary>Exercises the Metrics dashboard against a separate resource owner sharing its durable read service.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DatabaseMetricsDashboardTests</code></example>
public sealed class DatabaseMetricsDashboardTests
{
    private const string Page = "/ops/observability/database";
    private const string Fragment = "/ops/observability/current?view=database";
    private const string Collect = Page + "/collect?resourceId=";
    private static readonly DatabaseMetricsDescriptor Engine = Descriptor("server", "Engine", "sqlserver", "instance", "");
    private static readonly DatabaseMetricsDescriptor Catalog = Descriptor("catalog", "Catalog", "sqlserver", "database", Engine.ResourceId);
    private static readonly DatabaseMetricsDescriptor Orders = Descriptor("orders", "Catalog", "sqlserver", "database", Engine.ResourceId);
    private readonly FakeTimeProvider clock = new(DateTimeOffset.UtcNow);
    private readonly List<MetricsStorageObservation> pending = [];
    private readonly List<string> requests = [];

    /// <summary>A remote collector is selectable by resource across node and run links under a custom dashboard base.</summary>
    /// <example><code>await tests.Map_SharedScopes_KeepTheSelectionAndSeparateEngineMeasurements();</code></example>
    [Fact]
    public async Task Map_SharedScopes_KeepTheSelectionAndSeparateEngineMeasurements()
    {
        // Arrange
        await using var app = await this.StartAsync();
        await using var owner = this.Collector(app);
        await this.PublishAsync(owner, Engine, 1.5);
        await this.PublishAsync(owner, Orders, 54321);
        await this.PublishAsync(owner, Catalog, 12345);
        // Rolling windows exclude the current, unfinished second.
        this.clock.Advance(TimeSpan.FromSeconds(1));
        var run = Guid.NewGuid().ToString("N");
        using var sut = app.GetTestClient();

        // Act
        var html = await sut.GetStringAsync(Page + "?nodeId=another&runId=" + run + "&resourceId=" + Catalog.ResourceId);
        var instance = await sut.GetStringAsync(Fragment + "&allNodes=true&resourceId=" + Engine.ResourceId);
        var initial = await app.Services.GetRequiredService<DatabaseMetricsDashboardQueryService>().ReadSelectionAsync();

        // Assert
        html.ShouldContain("/ops/observability/routes?nodeId=another&amp;runId=" + run + "&amp;resourceId=" + Catalog.ResourceId);
        html.ShouldContain("/ops/observability/current?view=database&amp;nodeId=another");
        html.ShouldContain("/ops/observability/database/collect");
        html.ShouldContain(Catalog.ResourceId[..12]);
        html.ShouldContain(Orders.ResourceId[..12]);
        html.ShouldContain(">12.06</span>");
        html.ShouldContain(">KiB/s</span>");
        html.ShouldNotContain(">53.05</span>");
        html.ShouldContain(">1.5</span>");
        html.ShouldContain(">MiB/s</span>");
        html.ShouldContain(">10.25</span>");
        html.ShouldContain(">MiB</span>");
        html.ShouldContain(">0.000012</span>");
        html.ShouldNotContain("Last attempt");
        html.ShouldNotContain("Engine reads may use the OS cache");
        html.ShouldContain("\"unit\":\"MiB/s\",\"divisor\":1048576");
        html.ShouldContain("CPU cores used");
        html.ShouldContain("CPU utilization");
        html.ShouldContain(">37.5</span>");
        html.ShouldContain(">%</span>");
        html.ShouldNotContain("CPU time per interval");
        html.ShouldNotContain("cpu_time_ms");
        html.ShouldContain("permission denied");
        html.ShouldContain("Stale");
        html.ShouldNotContain("Observed (UTC)");
        html.ShouldNotContain("Serving process");
        html.ShouldNotContain(">Active</span>");
        html.ShouldContain("/ops/observability/health?nodeId=another&amp;runId=" + run + "&amp;resourceId=" + Catalog.ResourceId);
        html.ShouldContain("data-collection-enabled=\"true\"");
        var rows = MeasurementRows(html);
        rows.Select(row => row.Element("th").Value.Trim())
            .ShouldBe(["Throughput", "Operations", "Mean latency", "Data space", "Log space"]);
        foreach (var row in rows.Concat(MeasurementRows(instance)))
        {
            row.Elements("td").ShouldHaveSingleItem();
            row.Descendants("time").ShouldBeEmpty();
        }

        rows[0].Value.ShouldContain("Read");
        rows[0].Value.ShouldContain("Write");
        rows[2].Value.ShouldContain("0.000012");
        rows[2].Value.ShouldContain("permission denied");
        rows[3].Value.ShouldContain("Stale");
        rows[3].Value.ShouldContain("Used");
        rows[3].Value.ShouldContain("Free");
        html.ShouldNotContain("App Success");
        instance.ShouldContain("CPU cores used");
        instance.ShouldContain("CPU utilization");
        instance.ShouldContain("available CPU capacity used across all databases");
        WebUtility.HtmlDecode(instance).ShouldContain("aria-label=\"Expand Instance · CPU utilization chart\"");
        instance.ShouldNotContain("cpu_time_ms");
        instance.ShouldNotContain("Read throughput");
        instance.ShouldNotContain("metrics-selection");
        initial.Scopes.Select(item => item.Current.Descriptor.Scope).ShouldBe(["database", "instance"]);
        var cpu = initial.Scopes[1];
        cpu.Charts.Select(chart => chart.Title).ShouldBe(["CPU utilization", "CPU cores used"]);
        cpu.Charts[0].Unit.ShouldBe("%");
        cpu.Charts[0].Series.Single().Points.Single().Value.ShouldBe(37.5);
        cpu.Current.Values.Single(v => v.Name == "cpu_time_ms").Value.ShouldBe(45000);
        cpu.Current.Values.Single(v => v.Name == "cpu_utilization_percent").CpuCapacityCores.ShouldBe(4);
        initial.CanCollect.ShouldBeTrue();
        this.requests.ShouldBeEmpty();
    }

    /// <summary>Continuation pages expose public choices. A link beyond page one still resolves exactly.</summary>
    /// <example><code>await tests.Map_PagedSQLiteFiles_GroupByHostAndSeekThePinnedFile();</code></example>
    [Fact]
    public async Task Map_PagedSQLiteFiles_GroupByHostAndSeekThePinnedFile()
    {
        // Arrange
        await using var app = await this.StartAsync(pageSize: 1);
        await using var owner = this.Collector(app);
        var host = MetricsStorageIdentity.Hash("host");
        var first = Descriptor("first", "First", "sqlite", "database", host);
        var second = Descriptor("second", "Second", "sqlite", "database", host);
        await this.PublishAsync(owner, first, 101);
        await this.PublishAsync(owner, second, 202);
        using var sut = app.GetTestClient();

        // Act
        var page = await sut.GetFromJsonAsync<JsonElement>(Page + "/resources");
        var cursor = page.GetProperty("cursor").GetString();
        var more = await sut.GetFromJsonAsync<JsonElement>(Page + "/resources?cursor=" + Uri.EscapeDataString(cursor));
        var resource = more.GetProperty("resources")[0].GetProperty("resourceId").GetString();
        var html = await sut.GetStringAsync(Page + "?resourceId=" + resource);

        // Assert
        page.GetProperty("hasMore").GetBoolean().ShouldBeTrue();
        more.GetProperty("hasMore").GetBoolean().ShouldBeFalse();
        more.ToString().ShouldNotContain("payload");
        more.ToString().ShouldNotContain("lease");
        html.ShouldContain("host " + host[..12]);
        html.ShouldContain("value=\"" + resource + "\" selected");
        var pages = MeasurementRows(html).ShouldHaveSingleItem();
        pages.Value.ShouldContain("Database pages");
        pages.Value.ShouldContain("Allocated");
        pages.Value.ShouldContain("Occupied");
        pages.Value.ShouldContain("Free");
        html.ShouldNotContain("CPU cores used");
        (await sut.GetAsync(Page + "/resources?cursor=malformed")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await sut.GetAsync(Page + "?resourceId=bad")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await sut.GetAsync(Fragment + "&resourceId=&resourceId=" + resource)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    /// <summary>PostgreSQL buffer counters and block timing stay separate from the server I/O measurements.</summary>
    /// <example><code>await tests.Map_Postgres_GroupsDatabaseAndInstanceReadingsIndependently();</code></example>
    [Fact]
    public async Task Map_Postgres_GroupsDatabaseAndInstanceReadingsIndependently()
    {
        // Arrange
        await using var app = await this.StartAsync();
        await using var owner = this.Collector(app);
        var engine = Descriptor("cluster", "Cluster", "postgres", "instance", "");
        var database = Descriptor("products", "Products", "postgres", "database", engine.ResourceId);
        await this.PublishAsync(owner, engine, 8192);
        await this.PublishAsync(owner, database, 42);
        using var sut = app.GetTestClient();

        // Act
        var rows = MeasurementRows(await sut.GetStringAsync(Fragment + "&resourceId=" + database.ResourceId));
        var server = MeasurementRows(await sut.GetStringAsync(Fragment + "&resourceId=" + engine.ResourceId));

        // Assert
        rows.Length.ShouldBe(3);
        rows[0].Value.ShouldContain("Blocks read");
        rows[0].Value.ShouldContain("Hits");
        rows[0].Value.ShouldContain("42");
        rows[1].Value.ShouldContain("Block time per interval");
        rows[2].Value.ShouldContain("Database size");
        server.Length.ShouldBe(3);
        server[0].Value.ShouldContain("Throughput");
        server[0].Value.ShouldContain("KiB/s");
    }

    /// <summary>Cached selections stay readable during pause and retained inactive selections disappear on expiry.</summary>
    /// <example><code>await tests.ReadSelectionAsync_PausedInactiveAndExpired_NeverSubstitutesAnotherResource();</code></example>
    [Fact]
    public async Task ReadSelectionAsync_PausedInactiveAndExpired_NeverSubstitutesAnotherResource()
    {
        // Arrange
        await using var app = await this.StartAsync();
        await using var owner = this.Collector(app);
        await this.PublishAsync(owner, Catalog, 12345);
        var sut = app.Services.GetRequiredService<DatabaseMetricsDashboardQueryService>();
        var control = app.Services.GetRequiredService<IMetricsControl>();
        (await sut.ReadSelectionAsync(Catalog.ResourceId)).CanCollect.ShouldBeTrue();

        // Act
        control.Disable(MetricsActivity.Storage);
        var paused = await sut.ReadSelectionAsync(Catalog.ResourceId);
        control.Enable(MetricsActivity.Storage);
        await owner.GetRequiredService<MetricsResourceCoordinator>().ReleaseAsync();
        this.clock.Advance(TimeSpan.FromSeconds(2));
        var inactive = await sut.ReadSelectionAsync(Catalog.ResourceId);
        this.clock.Advance(TimeSpan.FromMinutes(3));
        var expired = await sut.ReadSelectionAsync(Catalog.ResourceId);

        // Assert
        paused.Catalog.Stale.ShouldBeTrue();
        paused.Scopes.ShouldHaveSingleItem();
        paused.CanCollect.ShouldBeFalse();
        inactive.Scopes.Single().Active.ShouldBe(false);
        inactive.CanCollect.ShouldBeFalse();
        expired.ResourceId.ShouldBe(Catalog.ResourceId);
        expired.Status.ShouldBe("missing");
        expired.Scopes.ShouldBeEmpty();
    }

    /// <summary>Initial selection may look past an engine and malformed payloads, while explicit invalid links never choose a fallback.</summary>
    /// <example><code>await tests.ReadSelectionAsync_PagedResources_PrefersAnActiveDatabaseAndRejectsBadMetadata();</code></example>
    [Fact]
    public async Task ReadSelectionAsync_PagedResources_PrefersAnActiveDatabaseAndRejectsBadMetadata()
    {
        // Arrange
        var now = this.clock.GetUtcNow();
        MetricsStorageRecord Checkpoint(DatabaseMetricsDescriptor descriptor) => new()
        {
            ResourceId = descriptor.ResourceId, Kind = MetricsStorageRecordKind.Checkpoint, OwnershipKind = MetricsOwnershipKind.SharedResource,
            SourceKey = "database_metrics", Feature = "database", ObservedAt = now.ToUnixTimeMilliseconds(),
            PayloadJson = JsonSerializer.Serialize(new DatabaseMetricsSnapshot(descriptor, now, true, false, []))
        };
        var engine = Checkpoint(Engine);
        var valid = Checkpoint(Catalog);
        var invalid = Checkpoint(Orders with { ParentId = Orders.ResourceId });
        var queries = Substitute.For<IMetricsStorageQueryService>();
        queries.ReadResourcesAsync("database_metrics", "database", null, Arg.Any<CancellationToken>()).Returns(
            Result<MetricsResourcePage>.Success(new([new(engine, true), new(invalid, true)], "next", true, true, false, 1, null)));
        queries.ReadResourcesAsync("database_metrics", "database", "next", Arg.Any<CancellationToken>()).Returns(
            Result<MetricsResourcePage>.Success(new([new(valid, true)], null, false, true, false, 1, null)));
        queries.ReadAsync(Arg.Any<MetricsStorageReadQuery>(), Arg.Any<CancellationToken>()).Returns(
            Result<MetricsStorageReadResult>.Success(new(1, now, [engine, valid], [], true, true, false, "ready", null)));
        var options = new MetricsStorageOptions();
        var sut = new DatabaseMetricsDashboardQueryService(queries, null, new MetricsControl(new(), options, this.clock), options);

        // Act
        var selection = await sut.ReadSelectionAsync();
        var malformed = await sut.ReadSelectionAsync("invalid");

        // Assert
        malformed.Status.ShouldBe("invalid");
        malformed.Scopes.ShouldBeEmpty();
        selection.Catalog.Complete.ShouldBeFalse();
        selection.Catalog.Resources.Select(choice => choice.Descriptor.ResourceId).ShouldBe([Catalog.ResourceId, Engine.ResourceId]);
        selection.ResourceId.ShouldBe(Catalog.ResourceId);
        await queries.Received(1).ReadAsync(Arg.Is<MetricsStorageReadQuery>(query => query.ResourceIds.Count == 2
            && query.ResourceIds.Contains(Catalog.ResourceId) && query.ResourceIds.Contains(Engine.ResourceId)), Arg.Any<CancellationToken>());
    }

    /// <summary>The dashboard action publishes exact markers. Only later worker and store publication changes the displayed numbers.</summary>
    /// <example><code>await tests.Collect_ActiveSelection_QueuesOnlySelectedScopes(false);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Collect_ActiveSelection_QueuesOnlySelectedScopes(bool instanceOnly)
    {
        // Arrange
        await using var app = await this.StartAsync();
        await using var owner = this.Collector(app);
        await this.PublishAsync(owner, Engine, 1.5);
        await this.PublishAsync(owner, Catalog, 22334);
        await this.PublishAsync(owner, Orders, 55555);
        var selected = instanceOnly ? Engine : Catalog;
        var store = app.Services.GetRequiredService<IMetricsStorageProvider>();
        using var sut = app.GetTestClient();
        sut.DefaultRequestHeaders.Add("X-Requested-With", "fetch");

        // Act
        var response = await sut.PostAsync(Collect + selected.ResourceId, null);
        var receipt = await response.Content.ReadFromJsonAsync<JsonElement>();
        var first = await store.ReadStateAsync(MetricsStorageIdentity.ResourceStateId(selected.ResourceId));
        var repeated = await sut.PostAsync(Collect + selected.ResourceId, null);
        var next = await store.ReadStateAsync(MetricsStorageIdentity.ResourceStateId(selected.ResourceId));

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        repeated.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        receipt.GetProperty("queued").GetInt32().ShouldBe(instanceOnly ? 1 : 2);
        receipt.GetProperty("rejected").GetInt32().ShouldBe(0);
        first.Value.PendingRequestId.ShouldNotBeNull();
        next.Value.PendingRequestId.ShouldBe(first.Value.PendingRequestId);
        (await store.ReadStateAsync(MetricsStorageIdentity.ResourceStateId(Orders.ResourceId))).Value.PendingRequestId.ShouldBeNull();
        this.requests.ShouldBeEmpty();
        var path = Fragment + "&resourceId=" + selected.ResourceId;
        var published = instanceOnly ? ">62.5</span>" : ">64.57</span>";
        (await sut.GetStringAsync(path)).ShouldNotContain(published);
        this.clock.Advance(TimeSpan.FromSeconds(10));
        await owner.GetRequiredService<MetricsResourceCoordinator>().RenewAsync();
        this.requests.Order().ShouldBe((instanceOnly ? new[] { Engine.ResourceId } : [Catalog.ResourceId, Engine.ResourceId]).Order());
        await this.PublishAsync(owner, selected, instanceOnly ? 2.5 : 66123);
        (await sut.GetStringAsync(path)).ShouldContain(published);
    }

    /// <summary>Malformed, foreign and ineligible requests leave the retained resource untouched.</summary>
    /// <example><code>await tests.Collect_InvalidAndPausedTargets_RejectsBeforeQueuing();</code></example>
    [Fact]
    public async Task Collect_InvalidAndPausedTargets_RejectsBeforeQueuing()
    {
        // Arrange
        await using var app = await this.StartAsync();
        await using var owner = this.Collector(app);
        await this.PublishAsync(owner, Catalog, 100);
        using var sut = app.GetTestClient();
        var action = Collect + Catalog.ResourceId;
        var control = app.Services.GetRequiredService<IMetricsControl>();

        // Act and assert
        (await sut.PostAsync(action, null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        sut.DefaultRequestHeaders.Add("X-Requested-With", "fetch");
        sut.DefaultRequestHeaders.Add("Origin", "https://foreign.invalid");
        (await sut.PostAsync(action, null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        sut.DefaultRequestHeaders.Remove("Origin");
        (await sut.PostAsync(Collect + "bad", null)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await sut.PostAsync(action + "&instanceId=" + Engine.ResourceId, null)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await sut.PostAsync(action + "&resourceId=" + Orders.ResourceId, null)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await sut.PostAsJsonAsync(action, new { target = Engine.ResourceId })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await sut.PostAsync(Collect + Orders.ResourceId, null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using (control.Suspend(MetricsActivity.Storage))
            (await sut.PostAsync(action, null)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        using (control.Suspend(MetricsActivity.Collection))
            (await sut.PostAsync(action, null)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await owner.GetRequiredService<MetricsResourceCoordinator>().ReleaseAsync();
        (await sut.PostAsync(action, null)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        this.requests.ShouldBeEmpty();
    }

    /// <summary>Database routes inherit the configured dashboard authentication policy.</summary>
    /// <example><code>await tests.Map_AuthenticatedDashboard_ProtectsTheDatabaseEndpoints();</code></example>
    [Fact]
    public async Task Map_AuthenticatedDashboard_ProtectsTheDatabaseEndpoints()
    {
        await using var app = await this.StartAsync(authorize: true);
        using var sut = app.GetTestClient();
        sut.DefaultRequestHeaders.Add("X-Requested-With", "fetch");

        (await sut.GetAsync(Page)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await sut.GetAsync(Page + "/resources")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await sut.PostAsync(Collect + Catalog.ResourceId, null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    /// <summary>Store failures report unavailable and empty or incomplete catalogs do not trigger app queries.</summary>
    /// <example><code>await tests.Map_FailedStore_ReportsUnavailableAndSkipsAppHistory();</code></example>
    [Fact]
    public async Task Map_FailedStore_ReportsUnavailableAndSkipsAppHistory()
    {
        // Arrange
        var queries = Substitute.For<IMetricsStorageQueryService>();
        queries.ReadResourcesAsync("database_metrics", "database", null, Arg.Any<CancellationToken>()).Returns(
            Result<MetricsResourcePage>.Success(new([], null, false, false, false, 1, null)),
            Result<MetricsResourcePage>.Failure("metrics-storage-pending"));
        queries.ReadAsync(Arg.Any<MetricsStorageReadQuery>(), Arg.Any<CancellationToken>()).Returns(
            Result<MetricsStorageReadResult>.Failure("metrics-storage-unavailable"));
        await using var app = await this.StartAsync(queries: queries);
        using var sut = app.GetTestClient();
        sut.DefaultRequestHeaders.Add("X-Requested-With", "fetch");

        // Act
        var empty = await sut.GetStringAsync(Fragment);
        var waiting = await sut.GetStringAsync(Fragment);
        var response = await sut.PostAsync(Collect + Catalog.ResourceId, null);

        // Assert
        empty.ShouldContain("Partial coverage");
        empty.ShouldContain("No retained database");
        waiting.ShouldContain("Waiting for the first database publication");
        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        await queries.DidNotReceive().ReadAsync(Arg.Is<MetricsStorageReadQuery>(query => query.Sources.Contains("app_metrics")), Arg.Any<CancellationToken>());
    }

    /// <summary>Measurement ages follow the matching resource and schedule independently of the lease or collection status.</summary>
    /// <example><code>tests.WithHealth_SeparateSchedules_KeepCollectionAndAgeIndependent();</code></example>
    [Fact]
    public void WithHealth_SeparateSchedules_KeepCollectionAndAgeIndependent()
    {
        var now = this.clock.GetUtcNow();
        var run = Guid.NewGuid();
        var rates = new MetricsGroupHealth(new("database", "rates", Catalog.ResourceId), "Catalog", TimeSpan.FromSeconds(30),
            now.AddHours(-1), now, now, now.AddSeconds(30), MetricsHealthState.Healthy, null);
        var sizes = rates with
        {
            Key = new("database", "sizes", Catalog.ResourceId), Interval = TimeSpan.FromMinutes(5),
            State = MetricsHealthState.Degraded, Reason = "timeout"
        };
        var report = new MetricsHealthReport("worker", run, 1, Catalog.ResourceId, 1, now, TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), 2, true, true, 1, 1, [rates, sizes], []);
        var health = MetricsHealthDashboardQueryService.Project(new(1, [], true, false, null), [report], now, TimeSpan.FromSeconds(1));
        var sample = new DatabaseMetricsSnapshot(Catalog, now, true, true,
            [new("read_bytes_per_second", 1024, now.AddSeconds(-72)), new("data_used_bytes", 1024, now.AddSeconds(-72), Bytes: 1024)]);
        var other = sample with { Descriptor = Orders };
        var sut = new DatabaseMetricsSelection(null, Catalog.ResourceId, [new(sample, true, []), new(other, true, [])], "ready", true);

        var result = sut.WithHealth(health);

        result.CanCollect.ShouldBeTrue();
        result.Scopes[0].Groups.ShouldBe([rates, sizes]);
        result.Scopes[0].Freshness["read_bytes_per_second"].ShouldBe(true);
        result.Scopes[0].Freshness["data_used_bytes"].ShouldBe(false);
        result.Scopes[1].Groups.ShouldBeEmpty();
        result.Scopes[1].Freshness.ShouldBeEmpty();
    }

    /// <summary>History omits skipped size groups and places gaps at failed attempts, interrupted cadence and authority changes.</summary>
    /// <example><code>tests.BuildSeries_SparseAttempts_PreservesRealPointsAndGaps();</code></example>
    [Fact]
    public void BuildSeries_SparseAttempts_PreservesRealPointsAndGaps()
    {
        // Arrange
        var start = this.clock.GetUtcNow();
        MetricsStorageRecord Point(int seconds, string state, bool sizes = false, long fence = 1)
        {
            var at = start.AddSeconds(seconds);
            var fields = new List<DatabaseMetricValue> { new("read_bytes_per_second", state == "baseline" ? null : 10, state == "stale" ? start : at, state) };
            if (sizes) fields.Add(new("data_allocated_bytes", 2048, at));
            var sample = new DatabaseMetricsSnapshot(Catalog, at, true, sizes, fields);
            return new()
            {
                ResourceId = Catalog.ResourceId, ResourceLeaseFence = fence, OwnershipKind = MetricsOwnershipKind.SharedResource,
                SourceKey = "database_metrics", Feature = "database", ObservedAt = at.ToUnixTimeMilliseconds(), PayloadJson = JsonSerializer.Serialize(sample)
            };
        }

        // Act
        var sut = DatabaseMetricsDashboardQueryService.BuildSeries(Catalog,
            [Point(0, "baseline", true), Point(30, "available"), Point(60, "stale"), Point(90, "available"),
                Point(120, "available", fence: 2), Point(300, "available", true, 2), Point(301, "available") with { PayloadVersion = 2 }],
            out var partial).SelectMany(chart => chart.Series).ToArray();

        // Assert
        partial.ShouldBeTrue();
        var rate = sut.Single(series => series.Field.Name == "read_bytes_per_second");
        rate.Points.Select(point => point.Value).ShouldBe(new double?[] { null, 10, null, 10, null, 10, null, 10 });
        rate.Points[2].At.ShouldBe(start.AddSeconds(60));
        var size = sut.Single(series => series.Field.Name == "data_allocated_bytes");
        size.Points.Where(point => point.Value.HasValue).Select(point => point.At).ShouldBe([start, start.AddMinutes(5)]);
    }

    /// <summary>Retained CPU time and core samples without a known denominator never become percentages.</summary>
    /// <example><code>tests.BuildSeries_OlderCpuHistory_PreservesCoresAndLeavesPercentageGaps();</code></example>
    [Fact]
    public void BuildSeries_OlderCpuHistory_PreservesCoresAndLeavesPercentageGaps()
    {
        var start = this.clock.GetUtcNow();
        MetricsStorageRecord Sample(int seconds, double? capacity)
        {
            var at = start.AddSeconds(seconds);
            var fields = new List<DatabaseMetricValue> { new("cpu_time_ms", 30000, at), new("cpu_cores", 1, at) };
            if (capacity.HasValue) fields.Add(new("cpu_utilization_percent", 100 / capacity, at) { CpuCapacityCores = capacity });
            return new()
            {
                ResourceId = Engine.ResourceId, OwnershipKind = MetricsOwnershipKind.SharedResource,
                SourceKey = "database_metrics", Feature = "database", ObservedAt = at.ToUnixTimeMilliseconds(),
                PayloadJson = JsonSerializer.Serialize(new DatabaseMetricsSnapshot(Engine, at, true, false, fields))
            };
        }

        var sut = DatabaseMetricsDashboardQueryService.BuildSeries(Engine, [Sample(0, null), Sample(30, 4)], out var partial);

        partial.ShouldBeFalse();
        sut.Single(chart => chart.Unit == "%").Series.Single().Points.Select(p => p.Value).ShouldBe(new double?[] { null, 25 });
        sut.Single(chart => chart.Unit == "cores").Series.Single().Points.Select(p => p.Value).ShouldBe(new double?[] { 1, 1 });
        sut.ShouldNotContain(chart => chart.Unit == "ms");
    }

    private static XElement[] MeasurementRows(string html)
    {
        var start = html.IndexOf("<tbody>", StringComparison.Ordinal);
        var end = html.IndexOf("</tbody>", start, StringComparison.Ordinal) + "</tbody>".Length;
        return XElement.Parse(html[start..end]).Elements("tr").ToArray();
    }

    private static DatabaseMetricsDescriptor Descriptor(string key, string label, string provider, string scope, string parent) =>
        new(MetricsStorageIdentity.Hash(key), provider, scope, parent, label, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5));

    private async Task<WebApplication> StartAsync(int pageSize = 100, bool authorize = false, IMetricsStorageQueryService queries = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(this.clock);
        builder.Services.AddMetricsStorage(configure: options => options.NodePageSize(pageSize));
        if (queries is not null) builder.Services.AddSingleton(queries);
        if (authorize)
        {
            builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, DashboardMetricClearTests.AnonymousHandler>("test", _ => { });
            builder.Services.AddAuthorization();
        }

        builder.Services.AddDashboard(options =>
        {
            options.WithGroupPath("/ops");
            if (authorize) options.Authorize();
            else options.AllowAnonymous();
            var paths = options.Build().EndpointPaths;
            paths.Metrics = "/observability";
            paths.MetricsContent = "/observability/current";
        });
        var app = builder.Build();
        if (authorize)
        {
            app.UseAuthentication();
            app.UseAuthorization();
        }

        app.MapEndpoints();
        await app.StartAsync();
        return app;
    }

    private ServiceProvider Collector(WebApplication app)
    {
        var services = new ServiceCollection();
        var identity = Substitute.For<INodeIdentityProvider>();
        identity.GetCurrent().Returns(new NodeIdentityProvider().GetCurrent() with { NodeId = "remote_collector", RunId = Guid.NewGuid() });
        services.AddSingleton(identity);
        services.AddSingleton<TimeProvider>(this.clock);
        services.AddSingleton(app.Services.GetRequiredService<IMetricsStorageProvider>());
        services.AddMetricsStorage(configure: options => options.Retention(TimeSpan.FromMinutes(2)));
        services.AddMetricsStorageSource("database_metrics", _ => new MetricsStorageSource("database_metrics", _ => this.pending.ToArray(), _ => { }, this.pending.Clear));
        var collector = services.BuildServiceProvider();
        collector.GetRequiredService<MetricsResourceCoordinator>().OnRequested("database", id => { this.requests.Add(id); return true; });
        return collector;
    }

    private async Task PublishAsync(IServiceProvider owner, DatabaseMetricsDescriptor descriptor, double number)
    {
        var coordinator = owner.GetRequiredService<MetricsStorageCoordinator>();
        var authority = await owner.GetRequiredService<MetricsResourceCoordinator>().AcquireAsync(descriptor.ResourceId, "database");
        authority.ShouldNotBeNull();
        var at = this.clock.GetUtcNow();
        var name = (descriptor.Provider, descriptor.Scope) switch
        {
            ("sqlite", _) => "page_allocated_bytes",
            ("postgres", "database") => "blocks_read_per_second",
            ("sqlserver", "instance") => "cpu_cores",
            _ => "read_bytes_per_second"
        };
        var fields = new List<DatabaseMetricValue> { new(name, number, at) };
        if (descriptor == Engine)
        {
            fields.Add(new("cpu_time_ms", number * 30000, at));
            fields.Add(new("cpu_utilization_percent", number / 4 * 100, at) { CpuCapacityCores = 4 });
        }

        if (descriptor == Catalog)
        {
            fields.Add(new("data_allocated_bytes", 10747904, at.AddMinutes(-1), "stale", "timeout", Bytes: 10747904));
            fields.Add(new("data_used_bytes", 1048576, at, Bytes: 1048576));
            fields.Add(new("write_bytes_per_second", 1572864, at));
            fields.Add(new("read_latency_ms", 0.000012, at));
            fields.Add(new("write_latency_ms", null, at, "unavailable", "permission-denied"));
        }

        var sample = new DatabaseMetricsSnapshot(descriptor, at, true, descriptor.Scope == "database", fields);
        var history = MetricsStorageObservation.Create("database_metrics", "sample", "database", at, sample) with
        {
            Owner = MetricsOwner.ForResource(descriptor.ResourceId), ResourceLeaseFence = authority.Fence, ResourceLeaseToken = authority.Token,
            CapturedGeneration = authority.Generation, CollectionRequestId = authority.CollectionRequestId
        };
        this.pending.Add(history);
        this.pending.Add(history with { Kind = MetricsStorageRecordKind.Checkpoint });
        await coordinator.CaptureAsync();
        await coordinator.FlushAsync();
        this.pending.Clear();
    }
}
