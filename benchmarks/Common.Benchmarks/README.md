# Common benchmarks

## Serialization

`ValueCodecBenchmarks` measures cache-independent codec work. It compares direct JSON byte-array materialization, forward-only asynchronous encoding, complete nonseekable decoding, and the adapter for the existing seek-dependent serializer. A separate pre-cancelled case verifies rejection before any encode work.

```powershell
dotnet run -c Release --project benchmarks/Common.Benchmarks -- --filter '*ValueCodecBenchmarks*'
```

The logical ASCII payload parameters are 256 bytes, 4 KiB and 64 KiB. JSON framing adds its own encoded bytes. Setup verifies a full round trip. Measured decodes validate their sentinel and payload length, and failures abort the benchmark rather than count as completed work. Both encode paths include their output allocation; the forward codec avoids a second `ToArray` copy.

The serializer adapter receives a seekable MemoryStream because its existing implementation accesses `Length` and rewinds `Position`. The forward-only decoder receives a stream that rejects seeking, `Length` and `Position`. These access requirements form part of each result; they must not be hidden by an automatic full-payload buffer.

Keep BenchmarkDotNet's raw reports and runtime/hardware metadata. Use at least five measured iterations after warm-up, repeat noisy runs, and state whether the measurement is CPU-, allocation- or I/O-limited. Pre-cancelled rejection is not successful serialization throughput. Compare cache overhead separately in the [application workloads](../Application.Benchmarks/Caching/README.md).

## UTF-8 truncation

`Utf8TruncationBenchmarks` compares the original full-input byte count with the length guard in `TruncateUtf8`. Setup checks that both paths return the same text. It measures one million ASCII characters with a 32-byte budget, fitting ASCII and multibyte strings, and a short multibyte string that needs truncation.

```powershell
dotnet run -c Release --project benchmarks/Common.Benchmarks -- --filter '*Utf8TruncationBenchmarks*'
```

## Smart enumerations

The enumeration suite uses four and 128 actual readonly fields per base type. It measures full
traversal, first and last ID and value hits, an ID-only JSON round trip, and the first ID lookup
in a fresh process. Warm setup checks the count, order, and declared instance identities. Cold
cleanup checks the result after timing.

The qualification uses baseline `44270191cd762432a3d0edf0bc74a108f8443f03` and the candidate in
this change. Copy the `Enumerations` fixture directory and the benchmark entry point into the baseline
checkout. Leave the baseline runtime source intact.

```bash
git worktree add --detach /tmp/bdk-enum-baseline 44270191cd762432a3d0edf0bc74a108f8443f03
cp -R benchmarks/Common.Benchmarks/Enumerations /tmp/bdk-enum-baseline/benchmarks/Common.Benchmarks/
cp benchmarks/Common.Benchmarks/Program.cs /tmp/bdk-enum-baseline/benchmarks/Common.Benchmarks/

dotnet build -c Release benchmarks/Common.Benchmarks
dotnet run -c Release --no-build --project benchmarks/Common.Benchmarks -- \
    --filter '*EnumerationWarmBenchmarks*' --job Dry --artifacts BenchmarkDotNet.Artifacts/enumerations/smoke
```

Set `root` to an absolute artifact directory. Build the benchmark project in Release in each
checkout first. Use the same CPU affinity for baseline-1, candidate-1, candidate-2, and baseline-2,
in that order.

```bash
output="$root/$run"
mkdir -p "$output"
taskset -c 3 dotnet run -c Release --no-build --project benchmarks/Common.Benchmarks -- \
    --filter '*EnumerationWarmBenchmarks*' --warmupCount 3 --iterationCount 5 --iterationTime 100 \
    --artifacts "$output/warm" > "$output/warm.log" 2>&1
taskset -c 3 dotnet run -c Release --no-build --project benchmarks/Common.Benchmarks -- \
    --filter '*EnumerationColdBenchmarks*' --artifacts "$output/cold" > "$output/cold.log" 2>&1
```

The cold job times one invocation in each of ten launches. Use a separate process for each
allocation sample to count managed allocations during the first lookup itself.

```bash
runner=benchmarks/Common.Benchmarks/bin/Release/net10.0/Common.Benchmarks.dll
{
    printf 'fixture,bytes\n'
    for fixture in StringValue4 StringValue128 DecimalValue4 DecimalValue128 StringId4 StringId128; do
        for launch in {1..10}; do
            bytes=$(taskset -c 3 dotnet "$runner" --enumeration-cold-allocation "$fixture")
            printf '%s,%s\n' "$fixture" "$bytes"
        done
    done
} > "$output/cold-allocations.csv"
```

Generate the comparison CSV from the four log directories.

```bash
python3 benchmarks/Common.Benchmarks/Enumerations/summarize.py "$root"
```

See the [qualification report](Enumerations/results.md) for the recorded comparisons and
the [per-case CSV](Enumerations/results.csv) for medians and allocated bytes per operation.
