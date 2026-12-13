// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

/// <summary>Compiles and exercises generated smart enumeration members in consumer code.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~EnumerationGeneratorTests</code></example>
public class EnumerationGeneratorTests
{
    /// <summary>Checks member reuse, qualified identities, partial declarations and generated lookups.</summary>
    /// <example><code>State.GetById(1);</code></example>
    [Fact]
    public void Generate_ConsumerDeclarations_CompileAndResolveMembers()
    {
        const string source = """
            #nullable enable
            using BridgingIT.DevKit.Common;
            using System.Collections.Generic;

            public partial class GlobalState : Enumeration
            {
                public static readonly GlobalState Draft = new(1, "Draft", ["internal"]);
                public IReadOnlyList<string?>? Tags { get; }
                public string Description => base.Value;
                public string this[int i] => Tags?[i] ?? "";
                public static string Kind { get; set; } = "";
                public new int Id => base.Id;
                public new int Value { get; }
            }

            public partial class GlobalState : Enumeration
            {
                public static readonly GlobalState Sent = new(2, "Sent");
            }

            namespace North
            {
                public partial class State : Enumeration
                {
                    public static readonly State Draft = new(1, "Draft");
                    private State(int id, string value) : base(id, value) { }
                    private State() { }
                    public static State[] GetAll() => [Draft];
                    public static State? GetById(int id) => id == 2 ? Draft : null;
                }
            }

            namespace South
            {
                internal partial class State : Enumeration
                {
                    public static readonly State Draft = new(1, "Draft");
                }
            }

            public static class Consumer
            {
                public static bool Run()
                {
                    GlobalState? exact = "Draft";
                    GlobalState? mismatch = "draft";
                    GlobalState? missing = 42;
                    North.State? north = 1;
                    South.State? south = 1;
                    return exact == GlobalState.Draft && exact?.Tags?[0] == "internal" &&
                        mismatch is null && missing is null && GlobalState.GetById(2) == GlobalState.Sent &&
                        GlobalState.Sent.Tags is null && north == North.State.Draft && North.State.GetById(2) == north && south == South.State.Draft;
                }
            }
            """;

        var results = Generate(source, out var output, out var diagnostics);
        diagnostics.ShouldBeEmpty();
        results.GeneratedSources.Select(generated => generated.HintName).ShouldBe(
            ["GlobalState.Enumeration.g.cs", "North.State.Enumeration.g.cs", "South.State.Enumeration.g.cs"], ignoreOrder: true);

        using var assembly = new MemoryStream();
        var emitted = output.Emit(assembly);
        emitted.Success.ShouldBeTrue(string.Join(Environment.NewLine, emitted.Diagnostics));
        var consumer = System.Reflection.Assembly.Load(assembly.ToArray()).GetType("Consumer");
        consumer.GetMethod("Run").Invoke(null, null).ShouldBe(true);
    }

    /// <summary>Reports unsupported declarations at their source identifiers.</summary>
    /// <example><code>public partial class Unsupported&lt;T&gt; : Enumeration { }</code></example>
    [Fact]
    public void Generate_UnsupportedTargets_ReportsDiagnosticsAtIdentifiers()
    {
        const string source = """
            using BridgingIT.DevKit.Common;
            public partial class Generic<T> : Enumeration { }
            public class Container
            {
                public partial class Nested : Enumeration { }
            }
            file partial class FileScoped : Enumeration { }
            """;

        var results = Generate(source, out _, out var diagnostics);

        results.GeneratedSources.ShouldBeEmpty();
        diagnostics.Select(diagnostic => diagnostic.Id).ShouldAllBe(id => id == "BDKENUM001");
        diagnostics.Select(diagnostic => source.Substring(diagnostic.Location.SourceSpan.Start,
            diagnostic.Location.SourceSpan.Length)).ShouldBe(["Generic", "Nested", "FileScoped"]);
    }

    /// <summary>Compiles reference metadata and hydrates it with nullable warnings treated as errors.</summary>
    /// <example><code>public string Description { get; private set; }</code></example>
    [Fact]
    public void Generate_NonNullableMetadata_CompilesAndHydratesDescriptions()
    {
        const string source = """
            #nullable enable
            using BridgingIT.DevKit.Common;
            using System.Text.Json;

            public sealed partial class MetadataState : Enumeration
            {
                public static readonly MetadataState Ready = new(1, "Ready", "Can be received.", "Order");
                public string Description { get; private set; }
                public string Category { get; } = "Order";
            }

            public static class Consumer
            {
                public static bool Run()
                {
                    var options = DefaultJsonSerializerOptions.Create();
                    var json = JsonSerializer.Serialize(MetadataState.Ready, options);
                    var restored = JsonSerializer.Deserialize<MetadataState>(json, options);
                    var unknown = JsonSerializer.Deserialize<MetadataState>(JsonSerializer.Serialize(
                        new { id = 99, value = "External", description = "External state." }), options);
                    return restored is not null && restored.Description == MetadataState.Ready.Description &&
                        restored.Category == "Order" && MetadataState.Ready.Category == "Order" &&
                        unknown is not null && unknown.Id == 99 && unknown.Description == "External state.";
                }
            }
            """;

        Generate(source, out var output, out var diagnostics, warningsAsErrors: true);
        diagnostics.ShouldBeEmpty();
        using var assembly = new MemoryStream();
        var emitted = output.Emit(assembly);
        emitted.Success.ShouldBeTrue(string.Join(Environment.NewLine, emitted.Diagnostics));
        var consumer = System.Reflection.Assembly.Load(assembly.ToArray()).GetType("Consumer");
        consumer.GetMethod("Run").Invoke(null, null).ShouldBe(true);
    }

    /// <summary>Preserves declared defaults and permits explicit zero, false, and empty overrides.</summary>
    /// <example><code>public bool Enabled { get; private set; } = true;</code></example>
    [Fact]
    public void Generate_PropertyInitializers_PreservesOmittedDefaults()
    {
        const string source = """
            #nullable enable
            using System;
            using BridgingIT.DevKit.Common;

            public enum DisplayMode { Compact = 1, Full = 2 }

            public sealed partial class DefaultedState : Enumeration
            {
                private const string DefaultCategory = "Order";
                public static readonly DefaultedState Standard = new(1, "Standard");
                public static readonly DefaultedState Custom = new(
                    2, "Custom", false, "Different", 0, 0m, DisplayMode.Compact, [], new DateOnly(2027, 1, 1));
                public bool Enabled { get; private set; } = true;
                public string Category { get; private set; } = DefaultCategory;
                public int LeadTimeDays { get; private set; } = 3;
                public decimal HandlingFee { get; private set; } = 12.5m;
                public DisplayMode Mode { get; private set; } = DisplayMode.Full;
                public string[] Tags { get; private set; } = ["internal"];
                public DateOnly EffectiveDate { get; private set; } = new(2026, 1, 1);
                public float Weight { get; private set; } = 1.5f;
                public double Tolerance { get; private set; } = 0.125d;
                public double Threshold { get; private set; } = double.PositiveInfinity;
                public int? OptionalDays { get; private set; } = 4;
                public char Marker { get; private set; } = '\'';
            }

            public static class Consumer
            {
                public static bool Run()
                {
                    var standard = DefaultedState.Standard;
                    var custom = DefaultedState.Custom;
                    return standard.Enabled && standard.Category == "Order" && standard.LeadTimeDays == 3 &&
                        standard.HandlingFee == 12.5m && standard.Mode == DisplayMode.Full &&
                        standard.Tags[0] == "internal" && standard.EffectiveDate == new DateOnly(2026, 1, 1) &&
                        standard.Weight == 1.5f && standard.Tolerance == 0.125d &&
                        double.IsPositiveInfinity(standard.Threshold) && standard.OptionalDays == 4 && standard.Marker == '\'' &&
                        !custom.Enabled && custom.Category == "Different" && custom.LeadTimeDays == 0 &&
                        custom.HandlingFee == 0m && custom.Mode == DisplayMode.Compact && custom.Tags.Length == 0 &&
                        custom.EffectiveDate == new DateOnly(2027, 1, 1);
                }
            }
            """;

        Generate(source, out var output, out var diagnostics, warningsAsErrors: true);
        diagnostics.ShouldBeEmpty();
        using var assembly = new MemoryStream();
        var emitted = output.Emit(assembly);
        emitted.Success.ShouldBeTrue(string.Join(Environment.NewLine, emitted.Diagnostics));
        var consumer = System.Reflection.Assembly.Load(assembly.ToArray()).GetType("Consumer");
        consumer.GetMethod("Run").Invoke(null, null).ShouldBe(true);
    }

    private static GeneratorRunResult Generate(string source, out Compilation output,
        out System.Collections.Immutable.ImmutableArray<Diagnostic> diagnostics, bool warningsAsErrors = false)
    {
        var tree = CSharpSyntaxTree.ParseText(source, path: "Consumer.cs");
        var trustedAssemblies = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        var references = trustedAssemblies.Split(Path.PathSeparator).Distinct()
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("EnumerationConsumer", [tree], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                generalDiagnosticOption: warningsAsErrors ? ReportDiagnostic.Error : ReportDiagnostic.Default));

        return CSharpGeneratorDriver.Create(new EnumerationPartialGenerator())
            .RunGeneratorsAndUpdateCompilation(compilation, out output, out diagnostics).GetRunResult().Results.Single();
    }
}
