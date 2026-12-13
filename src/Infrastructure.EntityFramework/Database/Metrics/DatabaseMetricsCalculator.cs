// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

/// <summary>Converts local cumulative readings into sparse interval measurements. Keep one calculator per collection run.</summary>
/// <example><code>var calculator = new DatabaseMetricsCalculator();
/// var values = calculator.Calculate(await reader.ReadAsync(request, token));</code></example>
public sealed class DatabaseMetricsCalculator
{
    private readonly Dictionary<string, DatabaseMetricsGroup> baselines = [];

    /// <summary>Forgets all rate baselines after interruption, ownership change or clear.</summary>
    /// <example><code>calculator.Reset();</code></example>
    public void Reset() => this.baselines.Clear();

    /// <summary>Calculates only the fields due in this attempt. Skipped size and rate groups remain untouched.</summary>
    /// <example><code>var values = calculator.Calculate(result);</code></example>
    public IReadOnlyList<DatabaseMetricValue> Calculate(DatabaseMetricsReadResult result)
    {
        var request = result.Request;
        var descriptor = request.Descriptor;
        var rates = result.Groups.FirstOrDefault(group => group.Name == "rates");
        var pairs = new List<(DatabaseMetricsCounter Current, DatabaseMetricsCounter Previous)>();
        var elapsed = TimeSpan.Zero;
        var timingWasEnabled = false;
        if (request.Rates)
        {
            this.baselines.Remove(descriptor.ResourceId, out var previous);
            if (rates is { Reason: null, Counters.Count: > 0 }
                && rates.Counters.All(c => !string.IsNullOrEmpty(c.Participant) && !string.IsNullOrEmpty(c.ResetMarker))
                && rates.Counters.DistinctBy(c => c.Participant).Count() == rates.Counters.Count)
            {
                this.baselines[descriptor.ResourceId] = rates;
                if (previous?.Counters.Count == rates.Counters.Count)
                {
                    timingWasEnabled = previous.Timing;
                    elapsed = request.TimeProvider.GetElapsedTime(previous.Timestamp, rates.Timestamp);
                    var byParticipant = previous.Counters.ToDictionary(c => c.Participant);
                    foreach (var counter in rates.Counters)
                    {
                        if (!byParticipant.TryGetValue(counter.Participant, out var prior) || prior.ResetMarker != counter.ResetMarker)
                        {
                            pairs.Clear();
                            break;
                        }

                        pairs.Add((counter, prior));
                    }
                }
            }
        }

        var values = new List<DatabaseMetricValue>();
        var now = request.TimeProvider.GetUtcNow();
        DatabaseMetricValue cores = null;
        foreach (var field in DatabaseMetricCatalog.GetDefinitions(descriptor.Provider, descriptor.Scope))
        {
            if (!(field.IsSize ? request.Sizes : request.Rates))
            {
                continue;
            }

            var name = field.Name;
            var groupName = name is "log_used_bytes" or "log_free_bytes" ? "log" : "sizes";
            var group = field.IsSize ? result.Groups.FirstOrDefault(g => g.Name == groupName) : rates;
            var observed = group?.ObservedAtUtc ?? now;
            if (group is null || group.Reason is not null)
            {
                values.Add(new(name, null, observed, "unavailable", group?.Reason ?? result.Reason ?? "read-failed"));
            }
            else if (field.IsSize)
            {
                var bytes = group.Sizes?.GetValueOrDefault(name);
                values.Add(bytes is >= 0
                    ? new(name, bytes.Value, observed, Bytes: bytes.Value)
                    : new(name, null, observed, "unavailable", "unsupported"));
            }
            else
            {
                try
                {
                    if (name is "cpu_cores" or "cpu_utilization_percent")
                    {
                        cores ??= Measure("cpu_cores", rates, timingWasEnabled, pairs, elapsed);
                        values.Add(name == "cpu_cores" ? cores : Utilization(cores, rates, pairs));
                    }
                    else
                    {
                        values.Add(Measure(name, rates, timingWasEnabled, pairs, elapsed));
                    }
                }
                catch (OverflowException)
                {
                    values.Add(new(name, null, observed, "unavailable", "read-failed"));
                }
            }
        }

        return values;
    }

    private static DatabaseMetricValue Utilization(DatabaseMetricValue cores, DatabaseMetricsGroup rates,
        List<(DatabaseMetricsCounter Current, DatabaseMetricsCounter Previous)> pairs)
    {
        const string Name = "cpu_utilization_percent";
        if (rates.Counters is not [{ CpuCapacityCores: { } capacity }] || !double.IsFinite(capacity) || capacity <= 0)
        {
            return new(Name, null, cores.ObservedAtUtc, "unavailable", "unsupported");
        }

        var result = cores with { Name = Name, CpuCapacityCores = capacity };
        if (cores.Value is not { } used) return result;
        if (pairs.Count != 1 || pairs[0].Previous.CpuCapacityCores != capacity)
        {
            return result with { Value = null, State = "baseline", Reason = "baseline" };
        }

        return result with { Value = Math.Min(100d, used / capacity * 100d) };
    }

    private static DatabaseMetricValue Measure(
        string name,
        DatabaseMetricsGroup group,
        bool timingWasEnabled,
        List<(DatabaseMetricsCounter Current, DatabaseMetricsCounter Previous)> pairs,
        TimeSpan elapsed)
    {
        DatabaseMetricValue Gap(string reason) => new(name, null, group.ObservedAtUtc, reason == "baseline" ? "baseline" : "unavailable", reason);

        var latency = name is "read_latency_ms" or "write_latency_ms";
        var timed = latency || name is "block_read_time_ms" or "block_write_time_ms";
        if (timed && !group.Timing)
        {
            return Gap("statistics-disabled");
        }

        if (group.Counters is not { Count: > 0 } || !group.Counters.Any(c => Counter(c, name).HasValue))
        {
            return Gap("unsupported");
        }

        if (elapsed <= TimeSpan.Zero || pairs.Count == 0 || (timed && !timingWasEnabled))
        {
            return Gap("baseline");
        }

        var total = 0m;
        var operations = 0L;
        var contributors = 0;
        var bytes = name is "read_bytes_per_second" or "write_bytes_per_second";
        foreach (var (current, previous) in pairs)
        {
            var next = Counter(current, name);
            var prior = Counter(previous, name);
            if (latency || bytes)
            {
                var count = name is "read_latency_ms" or "read_bytes_per_second" ? current.Reads : current.Writes;
                var before = name is "read_latency_ms" or "read_bytes_per_second" ? previous.Reads : previous.Writes;
                if (count is null && before is null)
                {
                    continue; // This PostgreSQL backend never performs this operation.
                }

                if (count is null || before is null || count < before || before < 0)
                {
                    return Gap("baseline");
                }

                if (next is null)
                {
                    return Gap("unsupported");
                }

                if (latency)
                {
                    operations = checked(operations + (count.Value - before.Value));
                }
            }

            if (next is null && prior is null)
            {
                continue;
            }

            if (next is null || prior is null || prior < 0 || next < prior)
            {
                return Gap("baseline");
            }

            var delta = next.Value - prior.Value;
            if (bytes && (current.OperationBytes.HasValue || previous.OperationBytes.HasValue))
            {
                if (current.OperationBytes is not > 0 || previous.OperationBytes != current.OperationBytes)
                {
                    return Gap("baseline");
                }

                delta *= current.OperationBytes.Value;
            }

            if (name is "cpu_time_ms" or "cpu_cores")
            {
                if (current.KernelMilliseconds is null || previous.KernelMilliseconds is null)
                {
                    return Gap("unsupported");
                }

                if (current.KernelMilliseconds < previous.KernelMilliseconds || previous.KernelMilliseconds < 0)
                {
                    return Gap("baseline");
                }

                delta += current.KernelMilliseconds.Value - previous.KernelMilliseconds.Value;
            }

            total += delta;
            contributors++;
        }

        if (contributors == 0)
        {
            return Gap("unsupported");
        }

        if (latency && operations == 0)
        {
            return Gap("idle");
        }

        var value = name switch
        {
            "cpu_cores" => (double)total / elapsed.TotalMilliseconds,
            "cpu_time_ms" or "block_read_time_ms" or "block_write_time_ms" => (double)total,
            "read_latency_ms" or "write_latency_ms" => (double)total / operations,
            _ => (double)checked((long)total) / elapsed.TotalSeconds
        };

        return double.IsFinite(value) && value >= 0 ? new(name, value, group.ObservedAtUtc) : Gap("read-failed");
    }

    private static decimal? Counter(DatabaseMetricsCounter row, string name) => name switch
    {
        "cpu_cores" or "cpu_time_ms" => row.UserMilliseconds,
        "read_operations_per_second" or "blocks_read_per_second" => row.Reads,
        "write_operations_per_second" => row.Writes,
        "buffer_hits_per_second" => row.BufferHits,
        "read_latency_ms" or "block_read_time_ms" => row.ReadMilliseconds,
        "write_latency_ms" or "block_write_time_ms" => row.WriteMilliseconds,
        "read_bytes_per_second" => row.OperationBytes.HasValue ? row.Reads : row.ReadBytes,
        "write_bytes_per_second" => row.OperationBytes.HasValue ? row.Writes : row.WriteBytes,
        _ => null
    };
}
