// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Integrations.Dashboard;

using BridgingIT.DevKit.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

/// <summary>Collects passive host snapshots once per render. An unavailable source does not hide the other catalogs.</summary>
/// <example><code>var client = snapshot.Clients.Single(c => c.Name == "shipping");</code></example>
public sealed record IntegrationSnapshot(
    IReadOnlyList<CertificateStatus> Certificates,
    IReadOnlyList<AccessTokenStatus> Tokens,
    IReadOnlyList<HttpClientStatus> Clients,
    IReadOnlyDictionary<string, ExternalApiStatus> Checks,
    IReadOnlyDictionary<string, string> Availability)
{
    /// <summary>Indicates that at least one configured catalog failed to return a snapshot.</summary>
    /// <example><code>var partial = snapshot.Unavailable;</code></example>
    public bool Unavailable => this.Availability.Values.Contains("Unavailable");

    internal static IntegrationSnapshot Read(HttpContext http)
    {
        var services = http.RequestServices;
        var availability = new Dictionary<string, string>();
        IReadOnlyList<T> ReadList<T>(string feature, Func<Result<IReadOnlyList<T>>?> read)
        {
            try
            {
                var result = read();
                if (result is { IsSuccess: true, Value: { } items })
                {
                    if (items.Count == 0)
                    {
                        availability[feature] = "No registrations";
                    }

                    return items;
                }

                availability[feature] = result is null ? "Not configured" : "Unavailable";
            }
            catch (Exception) when (!http.RequestAborted.IsCancellationRequested)
            {
                availability[feature] = "Unavailable";
            }

            return [];
        }

        var certificates = ReadList("certificates", () => services.GetService<ICertificateStatusProvider>()?.GetAll());
        var tokens = ReadList("access-tokens", () => services.GetService<IAccessTokenStatusProvider>()?.GetAll());
        var clients = ReadList("http-clients", () => services.GetService<IHttpClientStatusProvider>()?.GetStatus());
        var checks = new Dictionary<string, ExternalApiStatus>(StringComparer.Ordinal);
        foreach (var client in clients)
        {
            try
            {
                var status = services.GetService<IExternalApiCheck>()?.GetStatus(client.Name);
                if (status is { IsSuccess: true, Value: { } check })
                {
                    checks[client.Name] = check;
                }
            }
            catch (Exception) when (!http.RequestAborted.IsCancellationRequested)
            {
                // Leave this observation absent. Never retry by sending a request.
            }
        }

        return new(certificates, tokens, clients, checks, availability);
    }

    internal IEnumerable<(string Feature, string Name, string State, HealthStatus? Health, string Reason)> Health()
    {
        foreach (var certificate in this.Certificates)
        {
            yield return ("certificates", certificate.Name, IntegrationView.State(certificate), certificate.Health, certificate.ErrorCode);
        }

        foreach (var token in this.Tokens)
        {
            yield return ("access-tokens", token.Name, token.State, token.Health, token.LastFailure);
        }

        foreach (var client in this.Clients)
        {
            var check = this.Checks.GetValueOrDefault(client.Name);
            yield return ("http-clients", client.Name, client.ConfigurationError ? "Configuration error" : check?.State ?? "Unavailable",
                check?.ReadinessContribution, check?.BlockedReason ?? check?.FailureReason);
        }
    }
}
