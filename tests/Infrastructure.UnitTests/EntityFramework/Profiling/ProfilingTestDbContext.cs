// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework.Profiling;

using BridgingIT.DevKit.Infrastructure.EntityFramework.Profiling;
using Microsoft.EntityFrameworkCore;

/// <summary>Counts context instances configured by the profiling provider during registration tests.</summary>
/// <example><code>using var context = new ProfilingTestDbContext(options);</code></example>
public sealed class ProfilingTestDbContext(DbContextOptions<ProfilingTestDbContext> options)
    : DbContext(options),
        IProfilingContext
{
    public static int InstancesCreated;

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        Interlocked.Increment(ref InstancesCreated);
        base.OnConfiguring(optionsBuilder);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ConfigureProfiling();
    }
}
