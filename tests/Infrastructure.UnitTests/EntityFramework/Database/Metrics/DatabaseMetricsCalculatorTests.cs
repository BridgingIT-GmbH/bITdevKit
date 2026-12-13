// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework;

using Infrastructure.EntityFramework;

/// <summary>Exercises the local interval calculations without a provider or a wall-clock delay.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DatabaseMetricsCalculatorTests</code></example>
public sealed class DatabaseMetricsCalculatorTests
{
    /// <summary>Engine CPU is the sum of user and kernel deltas over actual monotonic time.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Calculate_Cpu</code></example>
    [Fact]
    public void Calculate_Cpu_UsesBothProcessCountersAndActualElapsedTime()
    {
        var sut = new DatabaseMetricsCalculator();
        var engine = new DatabaseMetricsCounter("engine", "start", UserMilliseconds: 5000, KernelMilliseconds: 30) { CpuCapacityCores = 4 };
        sut.Calculate(Read(0, [engine], scope: "instance")).ShouldAllBe(value => value.State == "baseline");

        var values = sut.Calculate(Read(20, [engine with { UserMilliseconds = 35000, KernelMilliseconds = 10030 }], scope: "instance"));

        values.Single(v => v.Name == "cpu_time_ms").Value.ShouldBe(40000);
        values.Single(v => v.Name == "cpu_cores").Value.ShouldBe(2);
        var utilization = values.Single(v => v.Name == "cpu_utilization_percent");
        utilization.Value.ShouldBe(50);
        utilization.CpuCapacityCores.ShouldBe(4);
        sut.Calculate(Read(40, [engine with { UserMilliseconds = 50000 }], scope: "instance")).ShouldAllBe(value => value.State == "baseline");
    }

    /// <summary>Missing or changing CPU capacity leaves a gap without losing measured core usage.</summary>
    /// <example><code>tests.Calculate_CpuCapacityChanges_ResumesAfterAStableInterval();</code></example>
    [Fact]
    public void Calculate_CpuCapacityChanges_ResumesAfterAStableInterval()
    {
        var sut = new DatabaseMetricsCalculator();
        var counter = new DatabaseMetricsCounter("engine", "start", UserMilliseconds: 0, KernelMilliseconds: 0);
        Dictionary<string, DatabaseMetricValue> Sample(int seconds, long cpu, double? capacity) =>
            sut.Calculate(Read(seconds, [counter with { UserMilliseconds = cpu, CpuCapacityCores = capacity }], scope: "instance"))
                .ToDictionary(v => v.Name);

        Sample(0, 0, null);
        var unknown = Sample(30, 600, null);
        unknown["cpu_utilization_percent"].State.ShouldBe("unavailable");
        unknown["cpu_utilization_percent"].Value.ShouldBeNull();
        unknown["cpu_cores"].Value.ShouldBe(0.02);
        unknown["cpu_time_ms"].Value.ShouldBe(600);
        Sample(60, 1200, 4)["cpu_utilization_percent"].State.ShouldBe("baseline");
        Sample(90, 1800, 4)["cpu_utilization_percent"].Value.ShouldBe(0.5);
        Sample(100, 2300, 1.5)["cpu_utilization_percent"].State.ShouldBe("baseline");
        Sample(110, 9800, 1.5)["cpu_utilization_percent"].Value.ShouldBe(50);
        Sample(120, 9800, 1.5)["cpu_utilization_percent"].Value.ShouldBe(0);
        Sample(130, 24801, 1.5)["cpu_utilization_percent"].Value.ShouldBe(100);
        Sample(140, 25000, 0)["cpu_utilization_percent"].State.ShouldBe("unavailable");
    }

    /// <summary>Reordered files contribute their deltas before throughput and latency division.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Calculate_Weighted</code></example>
    [Fact]
    public void Calculate_WeightedFileDeltas_PreservesPrecisionAndLeavesIdleLatencyEmpty()
    {
        var sut = new DatabaseMetricsCalculator();
        var first = new DatabaseMetricsCounter("a", "start", 12, 4, long.MaxValue - 200, 4096, 25, 100);
        var second = first with { Participant = "b", ReadBytes = 1000 };
        sut.Calculate(Read(0, [first, second]));

        var values = sut.Calculate(Read(20, [
            second with { Reads = 21, ReadBytes = 2800, ReadMilliseconds = 55 },
            first with { Reads = 13, ReadBytes = long.MaxValue, ReadMilliseconds = 45 }
        ])).ToDictionary(v => v.Name);

        values["read_bytes_per_second"].Value.ShouldBe(100);
        values["read_operations_per_second"].Value.ShouldBe(0.5);
        values["read_latency_ms"].Value.ShouldBe(5);
        values["write_operations_per_second"].Value.ShouldBe(0);
        values["write_bytes_per_second"].Value.ShouldBe(0);
        values["write_latency_ms"].Value.ShouldBeNull();
        values["write_latency_ms"].Reason.ShouldBe("idle");
    }

    /// <summary>Counter resets, missing files, monotonic clock discontinuities and failures require fresh pairs.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Calculate_Interrupted</code></example>
    [Fact]
    public void Calculate_InterruptedCounters_ResumesOnlyFromComparableSamples()
    {
        var sut = new DatabaseMetricsCalculator();
        var file = new DatabaseMetricsCounter("1", "start", 7, 2, 70, 5, 6, 3);
        sut.Calculate(Read(0, [file]));
        var decreasing = sut.Calculate(Read(5, [file with { Reads = 3 }]));
        decreasing.Single(v => v.Name == "read_operations_per_second").State.ShouldBe("baseline");
        decreasing.Single(v => v.Name == "write_operations_per_second").Value.ShouldBe(0);

        sut.Calculate(Read(10, [file with { ResetMarker = "restart" }])).ShouldAllBe(v => v.State == "baseline");
        sut.Calculate(Read(15, [file with { Participant = "2", ResetMarker = "restart" }])).ShouldAllBe(v => v.State == "baseline");
        sut.Calculate(Read(20, [file, file with { Participant = "2" }])).ShouldAllBe(v => v.State == "baseline");
        sut.Calculate(Read(30, [file])).ShouldAllBe(v => v.State == "baseline");
        sut.Calculate(Read(30, [file])).ShouldAllBe(v => v.State == "baseline");
        var failure = DatabaseMetricsReadResult.Failed(Read(35, [file]).Request, "timeout");
        sut.Calculate(failure).ShouldAllBe(v => v.Reason == "timeout");
        sut.Calculate(Read(40, [file])).ShouldAllBe(v => v.State == "baseline");
        sut.Calculate(Read(50, [file])).Single(v => v.Name == "read_operations_per_second").Value.ShouldBe(0);
        sut.Reset();
        sut.Calculate(Read(60, [file])).ShouldAllBe(v => v.State == "baseline");
    }

    /// <summary>PostgreSQL 17 has fixed byte sizes per participant and backends with unsupported operations.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Calculate_Postgres17</code></example>
    [Fact]
    public void Calculate_Postgres17Rows_RequiresMatchingTimingAndOperationPopulations()
    {
        var sut = new DatabaseMetricsCalculator();
        var first = new DatabaseMetricsCounter("client", "start", 1, null, ReadMilliseconds: 1, OperationBytes: 8192);
        var second = new DatabaseMetricsCounter("worker", "start", 4, null, OperationBytes: 4096);
        sut.Calculate(Read(0, [first, second], "postgres", "instance"));

        var values = sut.Calculate(Read(20, [
            first with { Reads = 3, ReadMilliseconds = 25 },
            second with { Reads = 7 }
        ], "postgres", "instance")).ToDictionary(v => v.Name);

        values["read_bytes_per_second"].Value.ShouldBe((2 * 8192 + 3 * 4096) / 20d);
        values["read_operations_per_second"].Value.ShouldBe(0.25);
        values["read_latency_ms"].Reason.ShouldBe("unsupported");
        values["write_bytes_per_second"].Reason.ShouldBe("unsupported");
        values["write_operations_per_second"].Reason.ShouldBe("unsupported");
    }

    /// <summary>PostgreSQL timing gaps do not interrupt independent block statistics.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Calculate_Timing</code></example>
    [Fact]
    public void Calculate_TimingDisabled_RequiresNewTimeBaselineOnly()
    {
        var sut = new DatabaseMetricsCalculator();
        var row = new DatabaseMetricsCounter("db", "start", Reads: 1, BufferHits: 9, ReadMilliseconds: 0, WriteMilliseconds: 10);
        var disabled = sut.Calculate(Read(0, [row], "postgres", timing: false));
        disabled.Single(v => v.Name == "block_read_time_ms").Reason.ShouldBe("statistics-disabled");

        var restored = sut.Calculate(Read(20, [row with { Reads = 21 }], "postgres"));
        restored.Single(v => v.Name == "blocks_read_per_second").Value.ShouldBe(1);
        restored.Single(v => v.Name == "block_read_time_ms").State.ShouldBe("baseline");

        var values = sut.Calculate(Read(40, [row with { Reads = 41, BufferHits = 49, ReadMilliseconds = 23.75m }], "postgres"));
        values.Single(v => v.Name == "buffer_hits_per_second").Value.ShouldBe(2);
        values.Single(v => v.Name == "block_read_time_ms").Value.ShouldBe(23.75);
    }

    /// <summary>An aggregate byte overflow leaves independent operation counts and size timestamps intact.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Calculate_Overflow</code></example>
    [Fact]
    public void Calculate_OverflowAndIndependentSizes_LeavesUnaffectedFieldsAvailable()
    {
        var sut = new DatabaseMetricsCalculator();
        var file = new DatabaseMetricsCounter("a", "start", Reads: 10, ReadBytes: 0);
        var second = file with { Participant = "b" };
        var first = Read(0, [file, second]);
        sut.Calculate(first);
        var sizes = new DatabaseMetricsGroup("sizes", DateTimeOffset.UnixEpoch, Sizes: new Dictionary<string, long?>
        {
            ["data_allocated_bytes"] = long.MaxValue,
            ["data_used_bytes"] = null
        });

        var values = sut.Calculate(new(first.Request with { Rates = false, Sizes = true }, [sizes, new("log", Reason: "permission-denied")]));
        var result = sut.Calculate(Read(20, [
            file with { ReadBytes = long.MaxValue, Reads = 11 },
            second with { ReadBytes = 1, Reads = 19 }
        ]));

        values.Single(v => v.Name == "data_allocated_bytes").Bytes.ShouldBe(long.MaxValue);
        values.Single(v => v.Name == "data_allocated_bytes").ObservedAtUtc.ShouldBe(DateTimeOffset.UnixEpoch);
        values.Single(v => v.Name == "data_used_bytes").Value.ShouldBeNull();
        values.Single(v => v.Name == "log_used_bytes").Reason.ShouldBe("permission-denied");
        result.Count.ShouldBe(6);
        result.Single(v => v.Name == "read_bytes_per_second").Value.ShouldBeNull();
        result.Single(v => v.Name == "read_operations_per_second").Value.ShouldBe(0.5);
    }

    private static DatabaseMetricsReadResult Read(int second, DatabaseMetricsCounter[] counters, string provider = "sqlserver",
        string scope = "database", bool timing = true)
    {
        var descriptor = new DatabaseMetricsDescriptor("test", provider, scope, "", "Test", TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5));
        var request = new DatabaseMetricsReadRequest(descriptor, true, false, TimeSpan.FromSeconds(3), TimeProvider.System);
        var group = new DatabaseMetricsGroup("rates", DateTimeOffset.UnixEpoch.AddSeconds(second), second * TimeProvider.System.TimestampFrequency, counters, Timing: timing);
        return new(request, [group]);
    }
}
