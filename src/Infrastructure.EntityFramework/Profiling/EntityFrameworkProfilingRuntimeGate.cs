// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Profiling;

using Microsoft.EntityFrameworkCore;

/// <summary>Serializes runtime profiling maintenance within the current EF Core transaction.</summary>
/// <remarks>Combined maintenance locks this row before the operation coordination row. Operation writers skip this lock.</remarks>
/// <example>The runtime store acquires this gate before it checks for an active session and creates one if needed.</example>
public static class EntityFrameworkProfilingRuntimeGate
{
    internal static async Task<ProfilingRuntimeGateEntity> AcquireAsync<TContext>(TContext context, CancellationToken cancellationToken)
        where TContext : DbContext, IProfilingContext
    {
        if (context.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Runtime profiling coordination requires an owned relational transaction.");
        }

        var version = Guid.NewGuid();
        var changed = await context.Set<ProfilingRuntimeGateEntity>().Where(gate => gate.Id == 1)
            .ExecuteUpdateAsync(setters => setters.SetProperty(gate => gate.ConcurrencyVersion, version), cancellationToken).ConfigureAwait(false);
        if (changed == 0)
        {
            context.Set<ProfilingRuntimeGateEntity>().Add(new() { Id = 1, ConcurrencyVersion = version });
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        var gate = await context.Set<ProfilingRuntimeGateEntity>().SingleAsync(entity => entity.Id == 1, cancellationToken).ConfigureAwait(false);
        if (gate.DeletionRevision < 0)
        {
            throw new ArgumentException("Runtime profiling deletion state is invalid.");
        }

        return gate;
    }
}
