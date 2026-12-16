// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Hosting;

/// <summary>Renews used registrations that explicitly opted into background acquisition.</summary>
/// <example><code>tokens.Add("shipping", token =&gt; token.WithBackgroundRenewal());</code></example>
public sealed class TokenRenewalWorker(AccessTokenProvider provider, TimeProvider clock, IHostApplicationLifetime lifetime = null)
    : BackgroundWorkerService(BackgroundWorkerServiceOptions.Periodic(TimeSpan.FromSeconds(1)), lifetime ?? IntegrationLifetime.Standalone, clock)
{
    /// <inheritdoc />
    /// <example><code>var purpose = worker.Description;</code></example>
    public override string Description => "Renews active application access tokens.";

    /// <inheritdoc />
    protected override bool IsEnabled => provider.HasBackgroundRenewals();

    internal static DateTimeOffset ScheduleRetry(DateTimeOffset now, int failures) =>
        now.AddSeconds(Math.Min(1 << Math.Clamp(failures, 0, 9), 300));

    /// <inheritdoc />
    protected override Task ExecuteIterationAsync(CancellationToken cancellationToken) => provider.RenewDueAsync(cancellationToken);
}
