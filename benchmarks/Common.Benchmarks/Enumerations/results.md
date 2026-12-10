# Smart enumeration benchmark qualification

The baseline is `44270191cd762432a3d0edf0bc74a108f8443f03`. The candidate uses the enumeration
runtime and converter changes in this branch, copied into a separate checkout based on
`850c47990f27144d299f8abb5ceaecd70d620e3a`. Both checkouts use the same benchmark sources.

The measurements ran on December 8, 2026 on Linux 7.3.6 with an Intel Core i5-7600K at 3.80 GHz,
four logical cores, .NET SDK 10.0.404, .NET runtime 10.0.15, and BenchmarkDotNet 0.15.8.
The benchmark processes used CPU 3 and workstation GC. The runner could not raise process
priority on this host.

Each warm case runs three warm-up iterations and five 100 ms measured iterations. Each cold case
runs one timed invocation in each of ten fresh processes with no warm-up. Warm setup validates the
expected instances and complete declaration. The cold job validates the returned instance in
cleanup. The second pair reverses the order of the revisions.

The [CSV](results.csv) reports medians of all measured iterations or launches in nanoseconds.
It also records median managed allocations in bytes per operation. The warm cases use the
BenchmarkDotNet memory diagnostic. The cold allocation probe calls the lookup once per process
and reads the current thread's allocation counter immediately before and after the call. It uses
ten launches per case in each revision and validates the returned member after the allocation
sample. Cold timing and allocation measurements ran in separate batches with the same pair order.
The raw console logs, allocation samples, and runner reports are under `BenchmarkDotNet.Artifacts/enumerations/` in
the implementation checkout. See the [benchmark commands](../README.md#smart-enumerations) to
reproduce the runs.

## Warm lookup

All three bases cleared the 10% improvement requirement in both pairs.
This table uses the last ID in each 128-member declaration.

| Base | Pair 1 baseline → candidate | Pair 2 baseline → candidate |
| --- | ---: | ---: |
| `Enumeration` | 6.06 µs → 158 ns (97.4% less) | 6.94 µs → 132 ns (98.1% less) |
| `Enumeration<TValue>` | 6.94 µs → 115 ns (98.3% less) | 30.53 µs → 116 ns (99.6% less) |
| `Enumeration<TId, TValue>` | 6.15 µs → 164 ns (97.3% less) | 5.98 µs → 156 ns (97.4% less) |

Warm ID and value lookups allocated 0 B per call across all fixtures.
The four-member warm cases and every JSON case passed the repeatability gates
for latency and managed allocations. The 128-member integer-ID decimal baseline varied in
the second pair. Its five last-ID iterations ranged from 15.64 µs to 42.65 µs.

## First lookup in a fresh process

The candidate took 8.39–11.47 ms on the first lookup. The baseline took 1.57–3.76 ms.
The first lookup builds and validates the index. The allocation probe recorded higher
first-use allocations for all six cases.

| Base | Members | Pair 1 median | Pair 2 median | Managed bytes per lookup |
| --- | ---: | ---: | ---: | ---: |
| `Enumeration` | 4 | 1.74 ms → 8.93 ms | 1.67 ms → 9.22 ms | 1,528 → 5,880 |
| `Enumeration` | 128 | 2.49 ms → 10.27 ms | 2.52 ms → 11.47 ms | 19,104 → 53,800 |
| `Enumeration<TValue>` | 4 | 1.79 ms → 8.39 ms | 1.67 ms → 9.08 ms | 1,568 → 5,584 |
| `Enumeration<TValue>` | 128 | 3.76 ms → 10.81 ms | 3.51 ms → 11.43 ms | 20,136 → 54,496 |
| `Enumeration<TId, TValue>` | 4 | 1.93 ms → 8.94 ms | 1.57 ms → 8.89 ms | 1,496 → 5,816 |
| `Enumeration<TId, TValue>` | 128 | 2.76 ms → 10.48 ms | 2.54 ms → 10.34 ms | 19,072 → 53,736 |
