// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.UnitTests.ActiveEntity;

using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Repositories;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

/// <summary>Compiles consumer code with the ActiveEntity and typed ID generators.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntityGeneratorRegressionTests</code></example>
public class ActiveEntityGeneratorRegressionTests
{
    /// <summary>Compiles generated finders and equality specifications for generic smart enums.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Generate_GenericSmartEnums_CompileFindersAndSpecifications</code></example>
    [Fact]
    public void Generate_GenericSmartEnums_CompileFindersAndSpecifications()
    {
        AssertCompiles("""
            using BridgingIT.DevKit.Common;
            using BridgingIT.DevKit.Domain;

            namespace Ledger;

            public class Lane(string id) : Enumeration<string, string>(id, id) { }
            public class Priority(int id) : Enumeration<string>(id, "priority") { }

            [ActiveEntityFeatures(ActiveEntityFeatures.ConventionFinders | ActiveEntityFeatures.Specifications)]
            public partial class Entry : ActiveEntity<Entry, int>
            {
                public Lane Lane { get; set; }
                public Priority Priority { get; set; }
            }

            public static class Consumer
            {
                public static object Read(ActiveEntityContext<Entry, int> ctx, Lane lane, Priority priority) =>
                    (Entry.FindOneByLaneAsync(ctx, lane), Entry.FindAllByPriorityAsync(priority),
                    Entry.Specifications.LaneNotEquals(lane), Entry.Specifications.PriorityEquals(priority));
            }
            """);
    }

    /// <summary>Reports colliding generated specification signatures at the property and keeps valid overloads.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Generate_SpecificationsWithCollidingSignatures</code></example>
    [Fact]
    public void Generate_SpecificationsWithCollidingSignatures_ReportPropertyDiagnostic()
    {
        var tree = CSharpSyntaxTree.ParseText("""
            #nullable enable
            using BridgingIT.DevKit.Domain;

            namespace Ledger;

            [ActiveEntityFeatures(ActiveEntityFeatures.Specifications)]
            public partial class Entry : ActiveEntity<Entry, int>
            {
                public string Name { get; set; } = "";
                public string? NameNot { get; set; }
                public int Code { get; set; }
                public string CodeNot { get; set; } = "";

                public static object[] UseSpecifications() =>
                    [Specifications.NameNotEquals("test"), Specifications.NameNotNotEquals(null),
                        Specifications.CodeNotEquals(42), Specifications.CodeNotEquals("42")];
            }
            """, path: "Ledger.cs");

        CreateDriver().RunGeneratorsAndUpdateCompilation(CreateCompilation(tree), out var output, out var diagnostics);

        var diagnostic = diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("BDKAE003");
        diagnostic.GetMessage().ShouldContain("NameNotEquals");
        diagnostic.Location.SourceTree.ShouldBeSameAs(tree);
        tree.GetText().ToString(diagnostic.Location.SourceSpan).ShouldBe("NameNot");
        output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    /// <summary>Compiles parent queries with IDs generated in the same pass, including qualified keys across namespaces.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GeneratedParentQuery_TypedKeys_CompileWithConsumer</code></example>
    [Fact]
    public void GeneratedParentQuery_TypedKeys_CompileWithConsumer()
    {
        const string source = """
            using BridgingIT.DevKit.Common;
            using BridgingIT.DevKit.Domain;
            using BridgingIT.DevKit.Domain.Model;

            namespace Customers
            {
                [TypedEntityId<int>]
                public partial class Customer : ActiveEntity<Customer, CustomerId> { }
            }

            namespace Orders
            {
                using Customers;

                [TypedEntityId<int>, ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl | ActiveEntityFeatures.ParentQueries)]
                public partial class Order : OrderBase
                {
                    [ActiveEntityParentQuery(typeof(Customer), "ForCustomer")]
                    public Customers.CustomerId CustomerId { get; set; }

                    [ActiveEntityParentQuery(typeof(Customer), "ForPreviousCustomer")]
                    public override CustomerId PreviousCustomerId { get; set; }
                }

                public abstract class OrderBase : ActiveEntity<Order, OrderId>
                {
                    [ActiveEntityIgnore(ActiveEntityFeatures.ParentQueries)]
                    public virtual CustomerId PreviousCustomerId { get; set; }
                }

                public static class Consumer
                {
                    public static object Read(ActiveEntityContext<Order, OrderId> ctx, CustomerId customerId, FilterModel filter)
                {
                        var query = Order.Query(ctx).ForCustomer(customerId).Apply(filter).Take(1);
                    return (query.ToPagedListAsync(), query.ToIdsAsync(), query.ToPagedIdsAsync());
                }
                }
            }
            """;
        var first = AssertCompiles(source).GeneratedSources.Single(s => s.HintName.EndsWith("ParentQueries.g.cs"));
        var second = AssertCompiles(source).GeneratedSources.Single(s => s.HintName.EndsWith("ParentQueries.g.cs"));
        first.HintName.ShouldBe("Orders.Order.ActiveEntityParentQueries.g.cs");
        first.SourceText.ToString().ShouldBe(second.SourceText.ToString());
        first.SourceText.ToString().ShouldNotContain("ForPreviousCustomer");
    }

    /// <summary>Reports invalid parent definitions and overlapping extension signatures at their declarations.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GeneratedParentQuery_InvalidDeclarations_ReportDiagnostics</code></example>
    [Fact]
    public void GeneratedParentQuery_InvalidDeclarations_ReportDiagnostics()
    {
        var tree = CSharpSyntaxTree.ParseText("""
            using BridgingIT.DevKit.Domain;

            namespace Ledger;

            public class Customer : ActiveEntity<Customer, int> { }

            [ActiveEntityFeatures(ActiveEntityFeatures.ParentQueries)]
            public partial class Order : ActiveEntity<Order, int>
            {
                [ActiveEntityParentQuery(typeof(Customer), "ForCustomer")] public int? CustomerId { get; set; }
                [ActiveEntityParentQuery(typeof(Customer), "ForWrongKey")] public string WrongKey { get; set; }
                [ActiveEntityParentQuery(typeof(Customer), "return")] public int InvalidName { get; set; }
                [ActiveEntityParentQuery(typeof(string), "ForWrongParent")] public int WrongParent { get; set; }
                [ActiveEntityParentQuery(typeof(Customer), "ForHidden")] private int Hidden { get; set; }
            }

            public static class OrderExtensions
            {
                public static ActiveEntityQueryBase<Order, int> ForCustomer(this ActiveEntityQueryBase<Order, int> q, int id) => q;
            }
            """, path: "Ledger.cs");
        var run = CreateDriver().RunGeneratorsAndUpdateCompilation(CreateCompilation(tree), out var output, out var diagnostics);
        diagnostics.Select(d => d.Id).ShouldBe(["BDKAE003", "BDKAE005", "BDKAE005", "BDKAE005", "BDKAE005"], ignoreOrder: true);
        diagnostics.ShouldAllBe(d => d.Location.SourceTree == tree);
        diagnostics.Where(d => d.Id == "BDKAE005").ShouldAllBe(d =>
            tree.GetText().ToString(d.Location.SourceSpan).StartsWith("ActiveEntityParentQuery"));
        run.GetRunResult().GeneratedTrees.ShouldBeEmpty();
        output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    /// <summary>Reports a parent query that would bind to an existing query method at the source attribute.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GeneratedParentQuery_QueryInstanceCollision</code></example>
    [Theory]
    [InlineData("int", "")]
    [InlineData("byte", "")]
    [InlineData("ParentId", "[TypedEntityId<int>]")]
    public void GeneratedParentQuery_QueryInstanceCollision_ReportsDiagnostic(string key, string typedId)
    {
        var tree = CSharpSyntaxTree.ParseText($$"""
            using BridgingIT.DevKit.Domain;
            using BridgingIT.DevKit.Domain.Model;
            namespace Ledger;

            {{typedId}}
            public partial class Parent : ActiveEntity<Parent, {{key}}> { }

            [ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl | ActiveEntityFeatures.ParentQueries)]
            public partial class Child : ActiveEntity<Child, int>
            {
                [ActiveEntityParentQuery(typeof(Parent), "Skip")]
                public {{key}} ParentId { get; set; }

                [ActiveEntityParentQuery(typeof(Parent), "ForParent")]
                public {{key}} OtherParentId { get; set; }

                public static object SelectForParent({{key}} id) => Query().ForParent(id);
            }
            """, path: "Ledger.cs");
        var driver = CreateDriver().RunGeneratorsAndUpdateCompilation(CreateCompilation(tree), out var output, out var diagnostics);

        var diagnostic = diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("BDKAE003");
        diagnostic.GetMessage().ShouldContain("Skip");
        diagnostic.Location.SourceTree.ShouldBeSameAs(tree);
        tree.GetText().ToString(diagnostic.Location.SourceSpan).ShouldBe("ActiveEntityParentQuery(typeof(Parent), \"Skip\")");
        var extensions = driver.GetRunResult().GeneratedTrees.Single(generated => generated.FilePath.EndsWith("ParentQueries.g.cs"));
        extensions.GetText().ToString().ShouldNotContain(" Skip(");
        output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    /// <summary>Verifies generated conversions and factory signatures for all supported ID backings.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Generate_EntityIdBackings_CompileWithConsumer</code></example>
    [Fact]
    public void Generate_EntityIdBackings_CompileWithConsumer()
    {
        AssertCompiles("""
            using System;
            using BridgingIT.DevKit.Domain.Model;

            namespace Ledger;

            [TypedEntityId<Guid>] public partial class Payment : Entity<PaymentId> { }
            [TypedEntityId<int>] public partial class Entry : Entity<EntryId> { }
            [TypedEntityId<long>] public partial class Batch : Entity<BatchId> { }
            [TypedEntityId<string>] public partial class Account : Entity<AccountId> { }

            public class Consumer
            {
                public (Guid, int, long, string) Read() =>
                    (PaymentId.Create(Guid.Empty), EntryId.Create(1), BatchId.Create(2L), AccountId.Create("cash"));
            }
            """);
    }

    /// <summary>Verifies that namespaces distinguish generated files for entities with the same name.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Generate_SameNameInDifferentNamespaces_CompileBothQueries</code></example>
    [Fact]
    public void Generate_SameNameInDifferentNamespaces_CompileBothQueries()
    {
        AssertCompiles("""
            using System;
            using BridgingIT.DevKit.Domain;
            using BridgingIT.DevKit.Domain.Model;

            namespace Billing
            {
                [TypedEntityId<Guid>, ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl)]
                public partial class Entry : ActiveEntity<Entry, EntryId> { }
            }

            namespace Fulfillment
            {
                [TypedEntityId<Guid>, ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl)]
                public partial class Entry : ActiveEntity<Entry, EntryId> { }
            }

            namespace Ledger
            {
                public class Consumer
                {
                    public object Read() => (Billing.Entry.Query(), Fulfillment.Entry.Query());
                }
            }
            """);
    }

    /// <summary>Verifies that callers can omit optional forwarder arguments.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Generate_OptionalForwarder_CompilesWithOmittedArguments</code></example>
    [Fact]
    public void Generate_OptionalForwarder_CompilesWithOmittedArguments()
    {
        AssertCompiles("""
            using System.Threading;
            using BridgingIT.DevKit.Domain;

            namespace Ledger;

            [ActiveEntityFeatures(ActiveEntityFeatures.Forwarders)]
            public partial class Entry : ActiveEntity<Entry, int> { }

            public static class EntryExtensions
            {
                public static string Describe(this ActiveEntity<Entry, int> _, string prefix = "entry", CancellationToken cancellationToken = default)
                    => prefix + cancellationToken.CanBeCanceled;
            }

            public class Consumer
            {
                public string Read() => Entry.Describe() + Entry.Describe(cancellationToken: CancellationToken.None);
            }
            """);
    }

    /// <summary>Compiles handwritten overloads alongside generated finders, query entry points, and forwarders.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Generate_HandwrittenOverloads_CoexistWithGeneratedMethods</code></example>
    [Fact]
    public void Generate_HandwrittenOverloads_CoexistWithGeneratedMethods()
    {
        AssertCompiles("""
            using BridgingIT.DevKit.Domain;

            namespace Ledger;

            [ActiveEntityFeatures]
            public partial class Entry : ActiveEntity<Entry, int>
            {
                public string Name { get; set; }

                public static int FindAllByNameAsync(int ticketNumber) => ticketNumber;
                public static int Query(int ticketNumber) => ticketNumber;
                public static int Describe<T>(int ticketNumber) => ticketNumber;
            }

            public static class EntryExtensions
            {
                public static string Describe(this ActiveEntity<Entry, int> _, int id) => id.ToString();
            }

            public class Consumer
            {
                public object Read(ActiveEntityContext<Entry, int> context) =>
                    (Entry.FindAllByNameAsync(42), Entry.FindAllByNameAsync("cash"), Entry.FindAllByNameAsync(context, "cash"),
                     Entry.Query(42), Entry.Query(), Entry.Query(context), Entry.Describe<int>(42), Entry.Describe(42));
            }
            """);
    }

    /// <summary>Reports cross-feature collisions at the extension and emits compatible forwarder overloads.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Generate_ForwardersCollidingWithOtherFeatures_ReportSourceDiagnostics</code></example>
    [Fact]
    public void Generate_ForwardersCollidingWithOtherFeatures_ReportSourceDiagnostics()
    {
        var tree = CSharpSyntaxTree.ParseText("""
            using System.Threading;
            using BridgingIT.DevKit.Domain;
            using BridgingIT.DevKit.Domain.Model;
            using BridgingIT.DevKit.Domain.Repositories;

            namespace Ledger;

            [TypedEntityId<int>, ActiveEntityFeatures]
            public partial class Entry : ActiveEntity<Entry, EntryId>
            {
                public string Name { get; set; }
            }

            public static class EntryExtensions
            {
                public static object Query(this ActiveEntity<Entry, EntryId> _) => new object();
                public static object Query(this ActiveEntity<Entry, EntryId> _, ActiveEntityContext<Entry, EntryId> context) => new object();
                public static int Query(this ActiveEntity<Entry, EntryId> _, int id) => id;
                public static object EntryQuery(this ActiveEntity<Entry, EntryId> _) => new object();
                public static object Specifications(this ActiveEntity<Entry, EntryId> _) => new object();
                public static int FindAllByNameAsync(this ActiveEntity<Entry, EntryId> _, string value,
                    FindOptions<Entry> options, CancellationToken ct) => 0;
            }

            public class Consumer
            {
                public object Read() => (Entry.Query(), Entry.Query(42), Entry.FindAllByNameAsync("cash"));
            }
            """, path: "Ledger.cs");
        CreateDriver().RunGeneratorsAndUpdateCompilation(CreateCompilation(tree), out var output, out var diagnostics);

        diagnostics.Select(d => (d.Id, d.Location.SourceTree.FilePath, tree.GetText().ToString(d.Location.SourceSpan)))
            .ShouldBe([
                ("BDKAE003", "Ledger.cs", "Query"), ("BDKAE003", "Ledger.cs", "Query"),
                ("BDKAE003", "Ledger.cs", "EntryQuery"),
                ("BDKAE003", "Ledger.cs", "Specifications"), ("BDKAE003", "Ledger.cs", "FindAllByNameAsync")
            ], ignoreOrder: true);
        output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    /// <summary>Verifies that a property exclusion applies only to the selected generation features.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Generate_ActiveEntityIgnore_RespectsFeatureFlags</code></example>
    [Theory]
    [InlineData("[ActiveEntityIgnore]", false, false)]
    [InlineData("[ActiveEntityIgnore(ActiveEntityFeatures.ConventionFinders)]", false, true)]
    [InlineData("[ActiveEntityIgnore(ActiveEntityFeatures.Specifications)]", true, false)]
    [InlineData("[ActiveEntityIgnore(ActiveEntityFeatures.ConventionFinders | ActiveEntityFeatures.Specifications)]", false, false)]
    [InlineData("[ActiveEntityIgnore(ActiveEntityFeatures.QueryDsl | ActiveEntityFeatures.ConventionFinders)]", false, true)]
    [InlineData("[ActiveEntityIgnore(ActiveEntityFeatures.QueryDsl | ActiveEntityFeatures.Forwarders)]", true, true)]
    [InlineData("[ActiveEntityIgnore(ActiveEntityFeatures.None)]", true, true)]
    public void Generate_ActiveEntityIgnore_RespectsFeatureFlags(string attribute, bool includeFinders, bool includeSpecifications)
    {
        var result = AssertCompiles($$"""
            using BridgingIT.DevKit.Domain;
            using BridgingIT.DevKit.Domain.Model;

            namespace Ledger;

            [TypedEntityId<int>, ActiveEntityFeatures]
            public partial class Entry : ActiveEntity<Entry, EntryId> { }

            public partial class Entry
            {
                {{attribute}}
                public int Revision { get; set; }

                public string Name { get; set; }
            }

            public static class EntryExtensions
            {
                public static string Describe(this ActiveEntity<Entry, EntryId> _, int revision) => revision.ToString();
            }

            public class Consumer
            {
                public object Read(ActiveEntityContext<Entry, EntryId> c) =>
                    (Entry.Query(c).Where(e => e.Revision == 7), Entry.Describe(7),
                        Entry.FindAllByNameAsync("cash"), Entry.Specifications.NameEquals("cash"));
            }
            """);

        var finders = result.GeneratedSources.Single(s => s.HintName.EndsWith(".ActiveEntityConventionFinders.g.cs")).SourceText.ToString();
        finders.Contains("FindOneByRevisionAsync(").ShouldBe(includeFinders);
        finders.Contains("FindAllByRevisionAsync(").ShouldBe(includeFinders);

        var specifications = result.GeneratedSources.Single(s => s.HintName.EndsWith(".ActiveEntitySpecifications.g.cs")).SourceText.ToString();
        specifications.Contains("RevisionEquals(").ShouldBe(includeSpecifications);
        specifications.Contains("RevisionGreaterThan(").ShouldBe(includeSpecifications);
    }

    /// <summary>Verifies that inherited property exclusions apply to overrides until replaced.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Generate_ActiveEntityIgnore_InheritsExclusionUntilOverridden</code></example>
    [Fact]
    public void Generate_ActiveEntityIgnore_InheritsExclusionUntilOverridden()
    {
        var result = AssertCompiles("""
            using BridgingIT.DevKit.Domain;

            namespace Ledger;

            [ActiveEntityFeatures(ActiveEntityFeatures.Specifications | ActiveEntityFeatures.ConventionFinders)]
            public partial class Entry : EntryBase
            {
                public override int ArchivedVersion { get; set; }

                [ActiveEntityIgnore(ActiveEntityFeatures.None)]
                public override int Revision { get; set; }
            }

            public abstract class EntryBase : ActiveEntity<Entry, int>
            {
                [ActiveEntityIgnore]
                public int InternalVersion { get; set; }

                [ActiveEntityIgnore]
                public virtual int ArchivedVersion { get; set; }

                [ActiveEntityIgnore]
                public virtual int Revision { get; set; }
            }

            public class Consumer
            {
                public object Read() => (Entry.FindAllByRevisionAsync(7), Entry.Specifications.RevisionEquals(7));
            }
            """);

        foreach (var source in result.GeneratedSources)
        {
            var generated = source.SourceText.ToString();
            generated.ShouldNotContain("InternalVersion");
            generated.ShouldNotContain("ArchivedVersion");
        }
    }

    /// <summary>Checks each feature flag, the default group, and opt-out on a split model.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Generate_FeatureSelection_EmitsOnlySelectedMembers</code></example>
    [Theory]
    [InlineData("[ActiveEntityFeatures]", 4)]
    [InlineData("[ActiveEntityFeatures(ActiveEntityFeatures.None)]", 0)]
    [InlineData("[ActiveEntityFeatures(ActiveEntityFeatures.Forwarders)]", 1, "Forwarders")]
    [InlineData("[ActiveEntityFeatures(ActiveEntityFeatures.ConventionFinders)]", 1, "ConventionFinders")]
    [InlineData("[ActiveEntityFeatures(ActiveEntityFeatures.Specifications)]", 1, "Specifications")]
    [InlineData("[ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl)]", 1, "QueryDsl")]
    [InlineData("[ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl | ActiveEntityFeatures.Specifications)]", 2)]
    public void Generate_FeatureSelection_EmitsOnlySelectedMembers(string attribute, int count, string suffix = null)
    {
        var result = AssertCompiles($$"""
            using BridgingIT.DevKit.Domain;

            namespace Ledger;

            {{attribute}}
            public partial class Ticket : TicketBase { }
            public partial class Ticket { public int? Priority { get; set; } }

            public abstract class TicketBase : ActiveEntity<Ticket, int>
            {
                public string Name { get; set; }
            }

            public static class TicketExtensions
            {
                public static string Describe(this ActiveEntity<Ticket, int> _) => "ticket";
            }
            """);

        var sources = result.GeneratedSources;
        sources.Length.ShouldBe(count);
        if (suffix is not null)
        {
            sources[0].HintName.ShouldEndWith($"ActiveEntity{suffix}.g.cs");
        }
    }

    /// <summary>Compiles calls to nullable and inherited query members on a model in the global namespace.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Generate_NullableAndInheritedProperties_CompileWithConsumer</code></example>
    [Fact]
    public void Generate_NullableAndInheritedProperties_CompileWithConsumer()
    {
        AssertCompiles("""
            #nullable enable
            using BridgingIT.DevKit.Domain;

            [ActiveEntityFeatures]
            public partial class Ticket : TicketBase
            {
                public string? Label { get; set; }
                public int? Priority { get; set; }
            }

            public abstract class TicketBase : ActiveEntity<Ticket, int>
            {
                public int Queue { get; set; }
            }

            public class Consumer
            {
                public async System.Threading.Tasks.Task ReadAsync()
                {
                    await Ticket.FindAllByLabelAsync(null);
                    await Ticket.FindAllByPriorityAsync(null);
                    await Ticket.FindOneByQueueAsync(1);
                    await Ticket.Query().Where(Ticket.Specifications.QueueEquals(1))
                        .Where(Ticket.Specifications.PriorityEquals(null))
                        .Where(Ticket.Specifications.LabelIsNull).ToListAsync();
                }
            }
            """);
    }

    /// <summary>Checks that rejected declarations report source locations and leave valid generation intact.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Generate_InvalidDeclarations_ReportDiagnosticLocations</code></example>
    [Fact]
    public void Generate_InvalidDeclarations_ReportDiagnosticLocations()
    {
        var tree = CSharpSyntaxTree.ParseText("""
            using BridgingIT.DevKit.Domain;
            using BridgingIT.DevKit.Domain.Model;

            namespace Ledger;

            [ActiveEntityFeatures] public class NotPartial : ActiveEntity<NotPartial, int> { }
            [ActiveEntityFeatures((ActiveEntityFeatures)32)] public partial class InvalidFlags : ActiveEntity<InvalidFlags, int> { }
            [ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl)] public partial class Duplicate : ActiveEntity<Duplicate, int>
            {
                public static int Query() => 0;
            }
            [ActiveEntityFeatures(ActiveEntityFeatures.ConventionFinders)] public partial class DuplicateFinder : ActiveEntity<DuplicateFinder, int>
            {
                public string Name { get; set; }
                public static int FindOneByNameAsync(string value,
                    BridgingIT.DevKit.Domain.Repositories.FindOptions<DuplicateFinder> options, System.Threading.CancellationToken ct) => 0;
            }
            [TypedEntityId<decimal>] public partial class UnsupportedBacking { }
            [TypedEntityId<int>] public class NotPartialId { }
            [TypedEntityId<int>, ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl)]
            public partial class Valid : ActiveEntity<Valid, ValidId> { }
            """, path: "Ledger.cs");

        var driver = CreateDriver().RunGenerators(CreateCompilation(tree));
        var result = driver.GetRunResult();
        result.Diagnostics.Select(diagnostic => (diagnostic.Id, diagnostic.Location.SourceTree.FilePath,
            tree.GetText().ToString(diagnostic.Location.SourceSpan))).ShouldBe([
                ("BDKID001", "Ledger.cs", "TypedEntityId<decimal>"),
                ("BDKID002", "Ledger.cs", "TypedEntityId<int>"),
                ("BDKAE001", "Ledger.cs", "ActiveEntityFeatures"),
                ("BDKAE002", "Ledger.cs", "ActiveEntityFeatures((ActiveEntityFeatures)32)"),
                ("BDKAE003", "Ledger.cs", "Query"),
                ("BDKAE003", "Ledger.cs", "FindOneByNameAsync")
            ], ignoreOrder: true);
        result.GeneratedTrees.Select(source => Path.GetFileName(source.FilePath))
            .ShouldBe(["Ledger.ValidId.g.cs", "Ledger.Valid.ActiveEntityQueryDsl.g.cs",
                "Ledger.DuplicateFinder.ActiveEntityConventionFinders.g.cs"], ignoreOrder: true);
    }

    /// <summary>Verifies that generated list queries use the supplied read behaviors.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Query_ExplicitContext_HonorsReadVeto</code></example>
    [Fact]
    public async Task Query_ExplicitContext_HonorsReadVeto()
    {
        var provider = Substitute.For<IActiveEntityEntityProvider<QueryLedgerEntry, int>>();
        var behavior = Substitute.For<IActiveEntityBehavior<QueryLedgerEntry>>();
        var error = new ValidationError("Rejected");
        behavior.BeforeFindAllAsync(Arg.Any<IFindOptions<QueryLedgerEntry>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result.Failure(error)));
        var context = new ActiveEntityContext<QueryLedgerEntry, int>(provider, [behavior]);

        var result = await QueryLedgerEntry.Query(context).ToListAsync();

        result.HasError<ValidationError>().ShouldBeTrue();
        await provider.DidNotReceive().FindAllAsync(
            Arg.Any<IEnumerable<ISpecification<QueryLedgerEntry>>>(), Arg.Any<IFindOptions<QueryLedgerEntry>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Verifies that reading the first row does not limit subsequent executions.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Query_FirstThenList_PreservesOriginalLimit</code></example>
    [Fact]
    public async Task Query_FirstThenList_PreservesOriginalLimit()
    {
        var provider = Substitute.For<IActiveEntityEntityProvider<QueryLedgerEntry, int>>();
        var entry = new QueryLedgerEntry { Id = 1 };
        provider.FindOneAsync(Arg.Any<IEnumerable<ISpecification<QueryLedgerEntry>>>(),
                Arg.Is<IFindOptions<QueryLedgerEntry>>(options => options.Take == 1), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<QueryLedgerEntry>.Success(entry)));
        provider.FindAllAsync(Arg.Any<IEnumerable<ISpecification<QueryLedgerEntry>>>(),
                Arg.Is<IFindOptions<QueryLedgerEntry>>(options => options.Take == 3), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<IEnumerable<QueryLedgerEntry>>.Success([entry])));
        var sut = QueryLedgerEntry.Query(new ActiveEntityContext<QueryLedgerEntry, int>(provider, [])).Take(3);

        (await sut.FirstAsync()).Value.ShouldBe(entry);
        (await sut.ToListAsync()).Value.ShouldBe([entry]);
    }

    private static GeneratorRunResult AssertCompiles(string source)
    {
        var driver = CreateDriver().RunGeneratorsAndUpdateCompilation(CreateCompilation(CSharpSyntaxTree.ParseText(source)),
            out var output, out var diagnostics);

        using var assembly = new MemoryStream();
        var result = output.Emit(assembly);
        var errors = diagnostics.Concat(result.Diagnostics).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        errors.ShouldBeEmpty(string.Join(Environment.NewLine, errors));
        return driver.GetRunResult().Results[1];
    }

    private static GeneratorDriver CreateDriver() =>
        CSharpGeneratorDriver.Create(new TypedEntityIdClassGenerator(), new ActiveEntityFeatureGenerator().AsSourceGenerator());

    private static CSharpCompilation CreateCompilation(SyntaxTree tree)
    {
        var trustedAssemblies = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        var references = trustedAssemblies.Split(Path.PathSeparator).Distinct()
            .Select(path => MetadataReference.CreateFromFile(path));
        return CSharpCompilation.Create("ActiveEntityConsumer", [tree], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }
}

/// <summary>Exercises the generated query API in a compiled consumer.</summary>
/// <example><code>var query = QueryLedgerEntry.Query(context);</code></example>
[ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl)]
public partial class QueryLedgerEntry : ActiveEntity<QueryLedgerEntry, int>;
