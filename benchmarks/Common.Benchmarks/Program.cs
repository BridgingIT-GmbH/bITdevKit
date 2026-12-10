// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common.Benchmarks;

using BenchmarkDotNet.Running;

/// <summary>Runs BenchmarkDotNet or a single cold allocation measurement.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Common.Benchmarks -- --list flat</code></example>
public static class Program
{
    /// <summary>Dispatches the supplied command-line arguments.</summary>
    /// <example><code>Program.Main(["--enumeration-cold-allocation", "StringValue128"]);</code></example>
    public static void Main(string[] args)
    {
        if (args is ["--enumeration-cold-allocation", var fixture])
        {
            Console.WriteLine(EnumerationColdAllocations.Measure(fixture));
            return;
        }

        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
}
