"""Produce paired enumeration medians and allocations from BenchmarkDotNet console logs."""

import argparse
import csv
from pathlib import Path
import re
from statistics import median
import sys


CASE = re.compile(r"^// Benchmark: Enumeration(?:Warm|Cold)Benchmarks<(\w+),[^>]+>\.(\w+):", re.MULTILINE)
SAMPLE = re.compile(r"^WorkloadActual\s+\d+: (\d+) op, ([\d.]+) ns,", re.MULTILINE)
ALLOCATION = re.compile(r"^// GC:\s+\d+ \d+ \d+ (\d+) (\d+)\s*$", re.MULTILINE)
VARIANTS = {"StringValue": "Enumeration", "DecimalValue": "Enumeration<TValue>",
            "StringId": "Enumeration<TId, TValue>"}
RUNS = ("baseline-1", "candidate-1", "baseline-2", "candidate-2")


def read_run(directory):
    measurements = {}
    cold_allocations = {}
    with (directory / "cold-allocations.csv").open(newline="", encoding="utf-8") as file:
        for record in csv.DictReader(file):
            cold_allocations.setdefault(record["fixture"], []).append(int(record["bytes"]))
    for kind, count, minimum_samples in (("warm", 36, 5), ("cold", 6, 10)):
        log = directory / f"{kind}.log"
        output = log.read_text(encoding="utf-8-sig")
        cases = CASE.split(output)[1:]
        if len(cases) != count * 3 or f"executed benchmarks: {count}" not in output:
            raise ValueError(f"{log} did not complete all {count} {kind} cases.")

        for fixture, operation, details in zip(cases[::3], cases[1::3], cases[2::3]):
            actual = SAMPLE.findall(details)
            if kind == "cold":
                allocated = cold_allocations.get(fixture, [])
                expected_allocations = minimum_samples
            else:
                allocated = [int(byte_count) / int(operations)
                             for byte_count, operations in ALLOCATION.findall(details)]
                expected_allocations = 1
            if (len(actual) < minimum_samples or len(allocated) < expected_allocations or
                    re.search(r"exited with code [1-9]", details)):
                raise ValueError(f"Missing measurements for {fixture}.{operation} in {log}.")
            variant, size = re.fullmatch(r"(\D+)(\d+)", fixture).groups()
            key = (kind, VARIANTS[variant], int(size), operation)
            measurements[key] = (
                median(float(ns) / int(operations) for operations, ns in actual),
                round(median(allocated)),
            )
    return measurements


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("artifacts", type=Path, help="directory with baseline-1, candidate-1, baseline-2, candidate-2")
    args = parser.parse_args()
    runs = [read_run(args.artifacts / run) for run in RUNS]
    if any(run.keys() != runs[0].keys() for run in runs[1:]):
        raise ValueError("The benchmark cases must match across both pairs.")

    writer = csv.writer(sys.stdout, lineterminator="\n")
    writer.writerow(["kind", "base", "size", "operation"] +
                    [f"{run}_{measurement}" for run in RUNS for measurement in ("median_ns", "bytes_per_op")])
    for key in runs[0]:
        row = [value for run in runs for value in (f"{run[key][0]:.3f}", run[key][1])]
        writer.writerow([*key, *row])


if __name__ == "__main__":
    main()
