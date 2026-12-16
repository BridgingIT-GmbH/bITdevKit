// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Diagnostics.HealthChecks;

/// <summary>Exposes passive snapshots from the same cache used for acquisition.</summary>
/// <example><code>var registrations = provider.GetAll();</code></example>
public sealed partial class AccessTokenProvider
{
    /// <inheritdoc />
    /// <example><code>var status = provider.GetStatus("shipping");</code></example>
    public Result<AccessTokenStatus> GetStatus(string name) =>
        this.entries.TryGetValue(name ?? "", out var entry)
            ? Result<AccessTokenStatus>.Success(this.Snapshot(entry))
            : Result<AccessTokenStatus>.Failure(TokenSources.Error("UnknownRegistration"));

    /// <inheritdoc />
    /// <example><code>var names = provider.GetAll().Value.Select(status =&gt; status.Name);</code></example>
    public Result<IReadOnlyList<AccessTokenStatus>> GetAll() =>
        Result<IReadOnlyList<AccessTokenStatus>>.Success(this.entries.Values.OrderBy(e => e.Registration.Name, StringComparer.OrdinalIgnoreCase)
            .Select(this.Snapshot).ToArray());

    private AccessTokenStatus Snapshot(Entry entry)
    {
        var registration = entry.Registration;
        lock (entry.Gate)
        {
            var expired = entry.Token?.ExpiresAt <= this.clock.GetUtcNow();
            var usable = entry.Token != null && !expired && this.CurrentBinding(entry.Token);
            var failure = registration.Invalid ?? entry.Failure;
            var state = !registration.Enabled ? "Disabled"
                : registration.Invalid != null ? "Configuration error"
                : entry.Flight != null ? entry.Token == null ? "Acquiring" : "Renewing"
                : usable ? "Usable"
                : failure != null ? "Failed"
                : expired ? "Expired" : entry.Token != null ? "Invalidated" : "Unused";

            HealthStatus? health = !registration.Enabled ? null
                : registration.Invalid != null || entry.UnresolvedFailure ? usable || !registration.Required ? HealthStatus.Degraded : HealthStatus.Unhealthy
                : usable ? HealthStatus.Healthy : null;

            return new AccessTokenStatus(
                registration.Name, registration.Enabled, registration.Endpoint?.Scheme == Uri.UriSchemeHttp, registration.Source, state,
                registration.Scopes, usable, registration.CertificateName, registration.CertificateBound,
                registration.SecretName, registration.Roots, registration.Bypass, entry.AcquiredAt,
                entry.Token?.ExpiresAt, entry.RenewAt, entry.RetryAt, failure,
                entry.History.Query(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, entry.History.Capacity),
                registration.Required, registration.Background, registration.Method, health);
        }
    }
}
