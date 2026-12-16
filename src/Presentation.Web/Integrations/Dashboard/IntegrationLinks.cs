// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Integrations.Dashboard;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

/// <summary>A direct dependency or reverse consumer with its last observed state.</summary>
/// <example><code>var url = link.Url;</code></example>
public sealed record IntegrationLink(string Role, string Name, string State, string Reason, string Url);

/// <summary>Builds bidirectional detail links from declared references and authorized local snapshots.</summary>
/// <example><code>var links = IntegrationLinks.GetLinks(http, snapshot, "certificates", name, authorizedSecrets);</code></example>
public static class IntegrationLinks
{
    /// <summary>Returns only links with a visible destination. Pass the Secrets snapshot only after read authorization.</summary>
    /// <example><code>var consumers = IntegrationLinks.GetLinks(http, snapshot, "secrets", key, secrets);</code></example>
    internal static IEnumerable<IntegrationLink> GetLinks(HttpContext http, IntegrationSnapshot snapshot, string feature, string name, SecretStatus secrets)
    {
        var options = http.RequestServices.GetRequiredService<DashboardEndpointsOptions>();
        var root = DashboardPath.Combine(http.Request.PathBase, options.GroupPath);
        var filters = IntegrationView.ReadFilters(http.Request.Query);
        if (secrets is not null && http.Request.Query["prefix"].FirstOrDefault() is { Length: > 0 } prefix)
        {
            filters["prefix"] = prefix;
        }

        string Link(string tab, string target)
        {
            var path = tab == "secrets" ? root + "/secrets" : IntegrationView.Path(root + "/integrations", tab);
            return path + QueryString.Create(filters).Add("name", target);
        }

        var states = snapshot.Health().ToArray();
        foreach (var edge in References(snapshot).Distinct())
        {
            if (string.IsNullOrEmpty(edge.Target))
            {
                continue;
            }

            var reverse = feature == edge.To && IntegrationView.Same(name, edge.Target);
            if (!reverse && (feature != edge.From || !IntegrationView.Same(name, edge.Source)))
            {
                continue;
            }

            var tab = reverse ? edge.From : edge.To;
            var target = reverse ? edge.Source : edge.Target;
            if (tab == "secrets")
            {
                if (secrets is not null)
                {
                    var status = secrets.Keys.FirstOrDefault(k => IntegrationView.Same(k.Name, target));
                    yield return new(edge.Role, target, status?.Outcome ?? "Not observed", null, Link(tab, target));
                }

                continue;
            }

            var observed = states.FirstOrDefault(s => s.Feature == tab && IntegrationView.Same(s.Name, target));
            if (observed.Name is not null)
            {
                var role = reverse ? $"Used by {IntegrationView.Tabs[tab]} · {edge.Role}" : edge.Role;
                yield return new(role, observed.Name, observed.State, observed.Reason, Link(tab, observed.Name));
            }
        }
    }

    private static IEnumerable<(string From, string Source, string To, string Target, string Role)> References(IntegrationSnapshot snapshot)
    {
        foreach (var certificate in snapshot.Certificates)
        {
            yield return ("certificates", certificate.Name, "secrets", certificate.SecretName, "Certificate material");
            yield return ("certificates", certificate.Name, "secrets", certificate.PasswordSecretName, "Certificate password");
        }

        foreach (var token in snapshot.Tokens)
        {
            var role = token.CertificateBound ? "Token binding" : token.AuthenticationMethod == "private_key_jwt" ? "Assertion signing" : "Mutual TLS";
            yield return ("access-tokens", token.Name, "certificates", token.CertificateName, role);
            yield return ("access-tokens", token.Name, "secrets", token.ClientSecretName, "Client credential");
            foreach (var root in token.TrustedCertificateAuthorities)
            {
                yield return ("access-tokens", token.Name, "certificates", root, "Issuer trust");
            }
        }

        foreach (var client in snapshot.Clients)
        {
            yield return ("http-clients", client.Name, "access-tokens", client.AccessToken, "Bearer token");
            yield return ("http-clients", client.Name, "certificates", client.ClientCertificate, "Mutual TLS");
            foreach (var root in client.TrustedCertificateAuthorities)
            {
                yield return ("http-clients", client.Name, "certificates", root, "Server trust");
            }

            foreach (var key in client.SecretKeys)
            {
                yield return ("http-clients", client.Name, "secrets", key, "HTTP credential");
            }
        }
    }
}
