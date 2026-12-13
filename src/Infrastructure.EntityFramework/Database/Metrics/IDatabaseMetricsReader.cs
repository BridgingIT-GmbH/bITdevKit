// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

/// <summary>Reads native counters and metadata for one registered resource on its collection worker.</summary>
/// <example><code>var result = await reader.ReadAsync(request, token);</code></example>
public interface IDatabaseMetricsReader
{
    /// <summary>Completes once all due reads and the independent connection have finished.</summary>
    /// <example><code>var sample = await reader.ReadAsync(request with { Sizes = false }, token);</code></example>
    Task<DatabaseMetricsReadResult> ReadAsync(DatabaseMetricsReadRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Describes the work due for one resource and the total remaining time to perform it.</summary>
/// <param name="Descriptor">The resource whose reader owns the connection settings.</param>
/// <param name="Rates">Request the supported counter group.</param>
/// <param name="Sizes">Request all supported size groups.</param>
/// <param name="Timeout">One budget shared by the connection, capability checks and queries.</param>
/// <param name="TimeProvider">The same monotonic clock for all samples in this collection run.</param>
/// <example><code>var request = new DatabaseMetricsReadRequest(database, true, true, TimeSpan.FromSeconds(3), clock);</code></example>
public sealed record DatabaseMetricsReadRequest(
    DatabaseMetricsDescriptor Descriptor,
    bool Rates,
    bool Sizes,
    TimeSpan Timeout,
    TimeProvider TimeProvider)
{
    /// <summary>Gets the configured CPU budget for this SQL Server instance, if supplied.</summary>
    /// <example><code>var limited = request with { CpuCapacityCores = 1.5 };</code></example>
    public double? CpuCapacityCores { get; init; }
}

/// <summary>Holds one file, statistics row or engine's cumulative readings in the local sampler.</summary>
/// <param name="Participant">The file or statistics row key within the group.</param>
/// <param name="ResetMarker">Identifies the engine start and statistics reset epoch.</param>
/// <param name="Reads">Read operations, or blocks read for PostgreSQL databases.</param>
/// <param name="Writes">Write operations.</param>
/// <param name="ReadBytes">Cumulative bytes read, when measured directly.</param>
/// <param name="WriteBytes">Cumulative bytes written, when measured directly.</param>
/// <param name="ReadMilliseconds">Cumulative read time if measured.</param>
/// <param name="WriteMilliseconds">Cumulative write time if measured.</param>
/// <param name="UserMilliseconds">Engine CPU time in user mode.</param>
/// <param name="KernelMilliseconds">Engine CPU time in kernel mode.</param>
/// <param name="BufferHits">PostgreSQL database buffer hits.</param>
/// <param name="OperationBytes">Fixed operation size for PostgreSQL 16 and 17.</param>
/// <example><code>var file = new DatabaseMetricsCounter("1", "epoch", Reads: 10, ReadBytes: 81920);</code></example>
public sealed record DatabaseMetricsCounter(
    string Participant,
    string ResetMarker,
    long? Reads = null,
    long? Writes = null,
    long? ReadBytes = null,
    long? WriteBytes = null,
    decimal? ReadMilliseconds = null,
    decimal? WriteMilliseconds = null,
    long? UserMilliseconds = null,
    long? KernelMilliseconds = null,
    long? BufferHits = null,
    long? OperationBytes = null)
{
    /// <summary>Gets the effective capacity of a SQL Server instance in logical cores, if known.</summary>
    /// <example><code>var capacity = counter.CpuCapacityCores;</code></example>
    public double? CpuCapacityCores { get; init; }
}

/// <summary>Contains one independently observed group or its bounded failure reason.</summary>
/// <param name="Name">The counter group rates, allocation group sizes, or SQL Server log occupancy group log.</param>
/// <param name="ObservedAtUtc">UTC observation time.</param>
/// <param name="Timestamp">Monotonic clock reading for interval calculations.</param>
/// <param name="Counters">Comparable participants for the rate group.</param>
/// <param name="Sizes">Checked byte counts by metric suffix. Null denotes an unavailable measurement.</param>
/// <param name="Timing">Whether the engine collects I/O timing statistics.</param>
/// <param name="Reason">A safe reason code when the group could not be collected.</param>
/// <example><code>var rates = new DatabaseMetricsGroup("rates", clock.GetUtcNow(), clock.GetTimestamp(), [file]);</code></example>
public sealed record DatabaseMetricsGroup(
    string Name,
    DateTimeOffset ObservedAtUtc = default,
    long Timestamp = 0,
    IReadOnlyList<DatabaseMetricsCounter> Counters = null,
    IReadOnlyDictionary<string, long?> Sizes = null,
    bool Timing = true,
    string Reason = null);

/// <summary>Returns the completed groups and a fallback reason for any groups the reader could not attempt.</summary>
/// <param name="Request">The due groups and clock used for this read.</param>
/// <param name="Groups">Independent observations for this attempt only.</param>
/// <param name="Reason">Failure code for a missing group, for example when opening timed out.</param>
/// <example><code>var result = new DatabaseMetricsReadResult(request, [rates]);</code></example>
public sealed record DatabaseMetricsReadResult(DatabaseMetricsReadRequest Request, IReadOnlyList<DatabaseMetricsGroup> Groups, string Reason = null)
{
    /// <summary>Marks all due groups unavailable without returning an exception or native diagnostic.</summary>
    /// <example><code>return DatabaseMetricsReadResult.Failed(request, "timeout");</code></example>
    public static DatabaseMetricsReadResult Failed(DatabaseMetricsReadRequest request, string reason) => new(request, [], reason);
}
