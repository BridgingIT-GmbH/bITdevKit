// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Services.Dashboard;

using System.Globalization;
using BridgingIT.DevKit.Application.Utilities;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using IResult = Microsoft.AspNetCore.Http.IResult;

/// <summary>Maps the Services dashboard and provides its navigation and overview card.</summary>
/// <example><code>services.AddDashboard();</code></example>
public sealed class BackgroundWorkerServicesDashboard(DashboardEndpointsOptions options) : EndpointsBase, IDashboardEndpoints, IDashboardPageProvider
{
    private const string ServicesPath = "/services";
    private const string Description = "Hosted background worker status and work history";
    private const string Icon = "gear-wide-connected";
    private const int PageOrder = 31;
    private readonly DashboardEndpointsOptions options = options ?? new();

    /// <inheritdoc />
    public override void Map(IEndpointRouteBuilder app)
    {
        if (!this.options.Enabled)
        {
            return;
        }

        var group = this.MapGroup(app, this.options).MapGroup(ServicesPath).WithTags("_bdk.Dashboard");
        group.MapGet("", (HttpContext context) => this.Render(context, null, fragment: false))
            .WithName("_bdk.Dashboard.Services")
            .WithSummary("Dashboard Services")
            .Produces<string>();
        group.MapGet("/content", (HttpContext context) => this.Render(context, null, fragment: true))
            .WithName("_bdk.Dashboard.ServicesContent")
            .WithSummary("Dashboard Services Content")
            .Produces<string>();
        group.MapGet("/{workerId:int}", (HttpContext context, int workerId) => this.Render(context, workerId, fragment: false))
            .WithName("_bdk.Dashboard.ServiceDetails")
            .WithSummary("Dashboard Services with a worker selected")
            .Produces<string>()
            .Produces(StatusCodes.Status404NotFound);
        group.MapGet("/{workerId:int}/content", (HttpContext context, int workerId) => this.Render(context, workerId, fragment: true))
            .WithName("_bdk.Dashboard.ServiceDetailsContent")
            .WithSummary("Dashboard Service Details Content")
            .Produces<string>()
            .Produces(StatusCodes.Status404NotFound);
    }

    /// <inheritdoc />
    public IEnumerable<DashboardPage> GetPages(HttpContext context)
    {
        yield return new("services", "Services", Icon, this.BuildOverviewPath(context))
        {
            Group = "bdk",
            GroupOrder = 0,
            Order = PageOrder,
            Description = Description,
            Card = this.GetCardAsync
        };
    }

    private ValueTask<DashboardPageCard> GetCardAsync(HttpContext context)
    {
        var statuses = GetWorkers(context.RequestServices).Select(worker => worker.GetStatus()).ToArray();
        var running = statuses.Count(status => status.IsRunning);
        var faulted = statuses.Count(status => status.Lifecycle == BackgroundWorkerLifecycle.Faulted);
        return ValueTask.FromResult(new DashboardPageCard("Services", "Hosted background workers", statuses.Length.ToString("N0", CultureInfo.InvariantCulture))
        {
            Detail = $"{running} running, {faulted} faulted",
            Icon = Icon,
            Group = "bdk",
            GroupOrder = 0,
            Order = PageOrder,
            Url = this.BuildOverviewPath(context)
        });
    }

    private IResult Render(HttpContext context, int? workerId, bool fragment)
    {
        var workers = GetWorkers(context.RequestServices);
        var overviewPath = this.BuildOverviewPath(context);
        if (workerId is { } requestedId && (requestedId <= 0 || requestedId > workers.Length))
        {
            return Results.NotFound();
        }

        if (fragment && workerId is { } id)
        {
            var worker = workers[id - 1];
            var contentPath = DashboardPath.Combine(overviewPath, id.ToString(CultureInfo.InvariantCulture), "content");
            var details = new ServicesDashboardModel(overviewPath, contentPath, [new(id, worker.GetStatus())], worker.GetWorkSnapshot())
            {
                WorkerDescription = worker.Description,
                LogOptions = context.RequestServices.GetService<ILogEntryService>() is not null ? this.options : null,
                PathBase = context.Request.PathBase.ToUriComponent(),
            };
            return Results.RazorSlice<Pages.Content, ServicesDashboardModel>(details);
        }

        var rows = workers.Select((worker, index) => new ServicesDashboardRow(index + 1, worker.GetStatus()))
            .OrderBy(row => row.Status.ServiceType.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Id)
            .ToArray();
        var overview = new ServicesDashboardModel(overviewPath, DashboardPath.Combine(overviewPath, "content"), rows)
        {
            SelectedWorkerId = workerId
        };

        return fragment
            ? Results.RazorSlice<Pages.Content, ServicesDashboardModel>(overview)
            : Results.RazorSlice<Pages.Index, ServicesDashboardModel>(overview);
    }

    private string BuildOverviewPath(HttpContext context) =>
        DashboardPath.Combine(context.Request.PathBase.Value, this.options.GroupPath, ServicesPath);

    private static BackgroundWorkerService[] GetWorkers(IServiceProvider services) =>
        services.GetServices<IHostedService>().OfType<BackgroundWorkerService>()
            .Distinct<BackgroundWorkerService>(ReferenceEqualityComparer.Instance).ToArray();
}

/// <summary>Identifies a hosted worker by registration order and carries its current status.</summary>
/// <param name="Id">The worker's identifier in the current host.</param>
/// <param name="Status">The worker's lifecycle and execution snapshot.</param>
/// <example><code>var row = new ServicesDashboardRow(1, worker.GetStatus());</code></example>
public sealed record ServicesDashboardRow(int Id, BackgroundWorkerServiceStatus Status);

/// <summary>Supplies the Services overview or a selected worker's monitoring view.</summary>
/// <param name="OverviewPath">The Services overview URL.</param>
/// <param name="ContentPath">The refresh URL for the current view.</param>
/// <param name="Workers">The workers shown in the view.</param>
/// <param name="Work">The selected worker's work snapshot, when viewing its details.</param>
/// <example><code>var model = new ServicesDashboardModel("/ops/services", "/ops/services/content", []);</code></example>
public sealed record ServicesDashboardModel(
    string OverviewPath, string ContentPath, IReadOnlyList<ServicesDashboardRow> Workers, BackgroundWorkSnapshot Work = null)
{
    /// <summary>Gets the worker whose dialog should open when the overview loads, if any.</summary>
    /// <example><code>new ServicesDashboardModel("/ops/services", "/ops/services/content", rows) { SelectedWorkerId = 1 };</code></example>
    public int? SelectedWorkerId { get; init; }

    /// <summary>Gets the selected worker's optional description for the details dialog.</summary>
    /// <example><code>new ServicesDashboardModel(overviewPath, contentPath, rows, work) { WorkerDescription = worker.Description };</code></example>
    public string WorkerDescription { get; init; }

    /// <summary>Gets the dashboard route options when stored logs are available.</summary>
    /// <example><code>var canLinkToLogs = model.LogOptions is not null;</code></example>
    public DashboardEndpointsOptions LogOptions { get; init; }

    /// <summary>Gets the application path prefix used by log links.</summary>
    /// <example><code>var prefix = model.PathBase;</code></example>
    public string PathBase { get; init; }

    internal static string OutcomeText(BackgroundWorkOutcome? outcome) => outcome switch
    {
        BackgroundWorkOutcome.TimedOut => "Timed out",
        null => "—",
        _ => outcome.ToString()
    };

    internal static string OutcomeBadge(BackgroundWorkOutcome? outcome) => outcome switch
    {
        BackgroundWorkOutcome.Succeeded => "text-bg-success",
        BackgroundWorkOutcome.Failed or BackgroundWorkOutcome.TimedOut => "text-bg-danger",
        BackgroundWorkOutcome.Partial or BackgroundWorkOutcome.Expired => "text-bg-warning",
        _ => "text-bg-secondary"
    };

    internal static string FormatTimestamp(DateTimeOffset? value) =>
        value?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "—";
}

/// <summary>Supplies a group of live or recent work rows to the dashboard.</summary>
/// <param name="Id">The section heading identifier.</param>
/// <param name="Title">The work group heading.</param>
/// <param name="EmptyMessage">The message shown when the group has no rows.</param>
/// <param name="Items">The work status rows.</param>
/// <example><code>var rows = new ServicesWorkTableModel("pending", "Pending", "No pending work.", []);</code></example>
public sealed record ServicesWorkTableModel(string Id, string Title, string EmptyMessage, IEnumerable<BackgroundWorkStatus> Items)
{
    /// <summary>Gets the dashboard route options when stored logs are available.</summary>
    /// <example><code>var canLinkToLogs = table.LogOptions is not null;</code></example>
    public DashboardEndpointsOptions LogOptions { get; init; }

    /// <summary>Gets the application path prefix used by log links.</summary>
    /// <example><code>var prefix = table.PathBase;</code></example>
    public string PathBase { get; init; }
}
