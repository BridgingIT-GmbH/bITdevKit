// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Integrations.Dashboard;

using System.Globalization;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Supplies a routed tab, its selected record and passive status data to the Razor slices.</summary>
/// <example><code>var selected = view.Name;</code></example>
public sealed record IntegrationView(
    string Root, string Tab, string Name, IReadOnlyDictionary<string, string> Filters,
    IntegrationSnapshot Snapshot, SecretStatus Secrets, DateTimeOffset Now, bool Manager)
{
    internal static readonly IReadOnlyDictionary<string, string> Tabs = new Dictionary<string, string>
    {
        ["certificates"] = "Certificates",
        ["access-tokens"] = "Access Tokens",
        ["http-clients"] = "HTTP Clients",
        ["diagnostics"] = "Diagnostics",
        ["health"] = "Health"
    };

    internal static async Task<IntegrationView> CreateAsync(HttpContext http, string tab)
    {
        var services = http.RequestServices;
        var options = services.GetRequiredService<DashboardEndpointsOptions>();
        var root = DashboardPath.Combine(http.Request.PathBase, options.GroupPath, "integrations");
        var query = http.Request.Query;
        var snapshot = IntegrationSnapshot.Read(http);
        var secrets = await IntegrationDashboardRegistration.CanReadSecretsAsync(http)
            ? services.GetService<SecretStatusProvider>()?.GetStatus() : null;
        return new(root, tab, query["name"].FirstOrDefault(), ReadFilters(query), snapshot, secrets,
            (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow(), http.Items.ContainsKey(typeof(AntiforgeryTokenSet)));
    }

    internal static Dictionary<string, string> ReadFilters(IQueryCollection query) =>
        new[] { "filter", "status", "source", "policy", "prefix" }.Where(key => !string.IsNullOrEmpty(query[key]))
            .ToDictionary(key => key, key => query[key].FirstOrDefault());

    internal static string Path(string root, string tab) => tab == "certificates" ? root : $"{root}/{tab}";

    internal string Url(string tab, string name = null, bool content = false) =>
        Path(this.Root, tab) + (content ? "/content" : "") + QueryString.Create(this.Filters)
            .Add(string.IsNullOrEmpty(name) ? QueryString.Empty : QueryString.Create("name", name));

    internal IEnumerable<CertificateStatus> FilteredCertificates()
    {
        bool Matches(string key, string value) => !this.Filters.TryGetValue(key, out var filter) || Same(value, filter);
        return this.Snapshot.Certificates
            .Where(c => c.Name.Contains(this.Filters.GetValueOrDefault("filter", ""), StringComparison.OrdinalIgnoreCase)
                && Matches("source", c.Source) && Matches("policy", c.FailurePolicy.ToString())
                && (Matches("status", State(c)) || Matches("status", c.LoadState.ToString())
                    || (Failed(c) && Matches("status", "Failed"))))
            .OrderBy(c => !c.IsAvailable && c.LoadState is CertificateLoadState.Failed or CertificateLoadState.Loaded ? 0
                : Failed(c) ? 1 : c.Validity is CertificateValidity.Critical or CertificateValidity.ExpiringSoon ? 2 : 3)
            .ThenBy(c => c.ExpiresAt ?? DateTimeOffset.MaxValue).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase);
    }

    internal static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal static bool Missing(CertificateStatus c) =>
        c.ErrorCode is "CertificateMissing" or "SourceMissing" or "CertificateSourceMissing" or "FileNotFound" or "SecretMissing";

    internal static bool Failed(CertificateStatus c) => !Missing(c) && (c.LoadState == CertificateLoadState.Failed || c.LastOutcome == "Failed");

    internal static string State(CertificateStatus c) => c.Validity switch
    {
        CertificateValidity.ExpiringSoon => "Expiring soon",
        CertificateValidity.NotYetValid => "Not yet valid",
        CertificateValidity.Unknown when Missing(c) => "Missing",
        CertificateValidity.Unknown when c.LoadState == CertificateLoadState.NotLoaded => "Not loaded",
        CertificateValidity.Unknown => c.LoadState.ToString(),
        _ => c.Validity.ToString()
    };

    internal static string Utc(DateTimeOffset? instant) => instant?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) ?? "—";

    internal static string Milliseconds(TimeSpan? duration) => duration is null ? "—" : $"{duration.Value.TotalMilliseconds:N1} ms";

    internal static string Remaining(DateTimeOffset? end, DateTimeOffset now) =>
        end is null ? "—" : end <= now ? "Expired" : (end.Value - now).ToString(@"d\d\ hh\h\ mm\m", CultureInfo.InvariantCulture);
}
