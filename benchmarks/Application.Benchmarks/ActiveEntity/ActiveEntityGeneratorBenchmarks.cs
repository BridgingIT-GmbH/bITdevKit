// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Benchmarks.ActiveEntity;

using BenchmarkDotNet.Attributes;
using BridgingIT.DevKit.Domain;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

/// <summary>Measures typed-ID and query generation on a fresh compilation, a repeat, and an unrelated edit.</summary>
/// <example><code>dotnet run -c Release --project benchmarks/Application.Benchmarks -- --filter '*ActiveEntityGeneratorBenchmarks*'</code></example>
[MemoryDiagnoser]
public class ActiveEntityGeneratorBenchmarks
{
    private CSharpCompilation input;
    private CSharpCompilation edited;
    private GeneratorDriver warm;
    private GeneratorDriver editedDriver;
    private bool useEdit;

    /// <summary>Gets or sets the number of annotated entities in the compilation.</summary>
    /// <example><code>benchmark.Entities = 100;</code></example>
    [ParamsSource(nameof(EntityCounts))]
    public int Entities { get; set; }

    /// <summary>Gets the selected compilation sizes.</summary>
    /// <example><code>var sizes = benchmark.EntityCounts;</code></example>
    public IEnumerable<int> EntityCounts => ActiveEntityBenchmarkStore.Smoke ? [1] : [1, 100, 500];

    /// <summary>Prepares fixed source references and validates that both generators emit sources for every model.</summary>
    /// <example><code>benchmark.Setup();</code></example>
    [GlobalSetup]
    public void Setup()
    {
        var prefix = "using System; using BridgingIT.DevKit.Domain; using BridgingIT.DevKit.Domain.Model; namespace Maintenance;";
        var declarations = string.Join(Environment.NewLine, Enumerable.Range(0, this.Entities).Select(index =>
            $"[TypedEntityId<Guid>, ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl)] public partial class Ticket{index} : ActiveEntity<Ticket{index}, Ticket{index}Id> {{ }}"));
        var model = CSharpSyntaxTree.ParseText(prefix + Environment.NewLine + declarations, path: "Tickets.cs");
        var unrelated = CSharpSyntaxTree.ParseText("public static class Unrelated { public const int Revision = 1; }", path: "Unrelated.cs");
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator).Distinct()
            .Select(path => MetadataReference.CreateFromFile(path));
        this.input = CSharpCompilation.Create("MaintenanceConsumer", [model, unrelated], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        this.edited = this.input.ReplaceSyntaxTree(unrelated, unrelated.WithChangedText(SourceText.From(
            "public static class Unrelated { public const int Revision = 2; }")));
        this.warm = CreateDriver().RunGenerators(this.input);
        this.editedDriver = CreateDriver().RunGenerators(this.input);
        var run = this.warm.GetRunResult();
        if (run.GeneratedTrees.Length != this.Entities * 2 || run.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            throw new InvalidOperationException("The ActiveEntity generator fixture did not produce both sources for all entities.");
        }

        Console.WriteLine($"Generator sources={run.GeneratedTrees.Length}, characters={run.GeneratedTrees.Sum(tree => tree.GetText().Length)}");
        var tracked = CSharpGeneratorDriver.Create(
            [new TypedEntityIdClassGenerator(), new ActiveEntityFeatureGenerator().AsSourceGenerator()],
            driverOptions: new GeneratorDriverOptions(default, trackIncrementalGeneratorSteps: true));
        var initial = tracked.RunGenerators(this.input);
        WriteOutputReasons("repeat", initial.RunGenerators(this.input));
        WriteOutputReasons("unrelated edit", initial.RunGenerators(this.edited));
    }

    /// <summary>Runs both generators with an unused driver.</summary>
    /// <example><code>var count = benchmark.Fresh();</code></example>
    [Benchmark(Baseline = true)]
    public int Fresh() => CreateDriver().RunGenerators(this.input).GetRunResult().GeneratedTrees.Length;

    /// <summary>Runs both generators again on unchanged inputs.</summary>
    /// <example><code>var count = benchmark.Repeat();</code></example>
    [Benchmark]
    public int Repeat() => (this.warm = this.warm.RunGenerators(this.input)).GetRunResult().GeneratedTrees.Length;

    /// <summary>Runs both generators after changing an unrelated declaration.</summary>
    /// <example><code>var count = benchmark.UnrelatedEdit();</code></example>
    [Benchmark]
    public int UnrelatedEdit()
    {
        this.useEdit = !this.useEdit;
        this.editedDriver = this.editedDriver.RunGenerators(this.useEdit ? this.edited : this.input);
        return this.editedDriver.GetRunResult().GeneratedTrees.Length;
    }

    private static GeneratorDriver CreateDriver() =>
        CSharpGeneratorDriver.Create(new TypedEntityIdClassGenerator(), new ActiveEntityFeatureGenerator().AsSourceGenerator());

    private static void WriteOutputReasons(string scenario, GeneratorDriver driver)
    {
        var reasons = driver.GetRunResult().Results[1].TrackedOutputSteps.Values.SelectMany(steps => steps)
            .SelectMany(step => step.Outputs).GroupBy(output => output.Reason)
            .Select(group => $"{group.Key}={group.Count()}");
        Console.WriteLine($"ActiveEntity output ({scenario}): {string.Join(", ", reasons)}");
    }
}
