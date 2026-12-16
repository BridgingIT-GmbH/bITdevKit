// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Secrets.Dashboard;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using BridgingIT.DevKit.Presentation.Web.Integrations.Dashboard;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Contains one metadata page and the optional selected key's metadata, without any value fields.</summary>
/// <example><code>var rows = view.Page.Items;</code></example>
public sealed record SecretsView(
    string Root, bool Deleted, string Prefix, string Cursor, SecretStatus Status, SecretPage Page,
    string Failure, SecretInfo Selected, SecretPage Versions, SecretEncryptionSummary Encryption,
    bool Manager, bool Writable, bool Create, DateTimeOffset Now, IReadOnlyList<IntegrationLink> Links,
    IReadOnlyDictionary<string, string> Filters)
{
    internal static async Task<SecretsView> CreateAsync(HttpContext http, bool deleted)
    {
        var services = http.RequestServices;
        var ct = http.RequestAborted;
        var options = services.GetRequiredService<DashboardEndpointsOptions>();
        var status = services.GetService<SecretStatusProvider>()?.GetStatus();
        var service = services.GetService<ISecretService>();
        var root = DashboardPath.Combine(http.Request.PathBase, options.GroupPath, "secrets");
        var query = http.Request.Query;
        var prefix = query["prefix"].FirstOrDefault();
        var cursor = query["cursor"].FirstOrDefault();
        var name = query["name"].FirstOrDefault();
        var manager = http.Items.ContainsKey(typeof(AntiforgeryTokenSet));
        var writable = manager && service is { AllowSecretOperations: true, Capabilities.Write: true } && status?.ConfigurationError != true;
        var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var filters = IntegrationView.ReadFilters(query);
        var page = new SecretPage([]);
        string failure = null;
        SecretEncryptionSummary encryption = null;
        SecretPage versions = null;
        SecretInfo selected = null;
        IntegrationLink[] links = [];

        if (service is null || status is null || status.ConfigurationError)
        {
            failure = status?.ConfigurationError == true ? "Configuration error" : "Unavailable";
        }
        else
        {
            var request = new SecretQuery(Prefix: prefix, ContinuationToken: cursor, Deleted: deleted);
            var result = deleted ? await service.ListDeletedAsync(request, ct) : await service.ListAsync(request, ct);
            if (result.IsSuccess)
            {
                page = result.Value;
            }
            else
            {
                failure = SecretFailure.Code(result);
                if (!deleted && failure is "SecretDenied" or "SecretUnsupported")
                {
                    page = new([], IsPartial: true);
                }
            }

            if (service.Capabilities.ReEncrypt && failure is not "SecretsNotReady")
            {
                var summary = await service.GetEncryptionSummaryAsync(ct);
                encryption = summary.IsSuccess ? summary.Value : null;
            }

            if (!deleted && SecretNames.IsValid(name) && failure is not "SecretsNotReady")
            {
                var info = await service.GetInfoAsync(name, ct);
                if (info.IsSuccess)
                {
                    selected = info.Value;
                    if (service.Capabilities.Versions)
                    {
                        var history = await service.ListVersionsAsync(name, new(ContinuationToken: query["versions"].FirstOrDefault()), ct);
                        versions = history.IsSuccess ? history.Value : null;
                    }
                }
                else
                {
                    failure = SecretFailure.Code(info);
                }

                if (IntegrationDashboardRegistration.Enabled(services.GetServices<IntegrationDashboardRegistration>(), options, "integrations"))
                {
                    links = IntegrationLinks.GetLinks(http, IntegrationSnapshot.Read(http), "secrets", name, status).ToArray();
                }
            }
        }

        return new(root, deleted, prefix, cursor, status, page, failure, selected, versions, encryption, manager,
            writable, writable && service.Capabilities.ConditionalCreate && !deleted && query["create"] == "true", now, links, filters);
    }

    internal string Url(bool? deleted = null, string name = null, string cursor = null, string versions = null, bool content = false, bool create = false)
    {
        var path = this.Root + ((deleted ?? this.Deleted) ? "/deleted" : "") + (content ? "/content" : "");
        var values = new Dictionary<string, string>(this.Filters)
        {
            ["prefix"] = this.Prefix, ["name"] = name, ["cursor"] = cursor, ["versions"] = versions, ["create"] = create ? "true" : null
        };
        return path + QueryString.Create(values.Where(pair => !string.IsNullOrEmpty(pair.Value)));
    }

    internal string State(SecretInfo info) => info.DeletedAt.HasValue ? "Deleted" :
        !info.Enabled ? "Disabled" : info.ExpiresAt <= this.Now ? "Expired" : "Available";
}
