// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

/// <summary>Exercises the shared behavior of the enumeration base classes.</summary>
/// <example><code>Enumeration.FromId&lt;OrderState&gt;(1);</code></example>
public class EnumerationContractTests
{
    /// <summary>Skips unrelated and null fields while retaining aliases to the same member.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAll_SkipsUnrelatedFieldsAndNullSlots_RetainsAliases</code></example>
    [Fact]
    public void GetAll_SkipsUnrelatedFieldsAndNullSlots_RetainsAliases()
    {
        var sut = Enumeration.GetAll<BasicState>().ToArray();

        sut.ShouldBe([BasicState.Draft, BasicState.Alias, BasicState.Submitted]);
        Enumeration.FromId<BasicState>(1).ShouldBeSameAs(BasicState.Draft);
    }

    /// <summary>Reports both conflicting fields even if a lookup matches an earlier field.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Lookup_ValidIdBeforeDuplicate_ReportsSameErrorAsGetAll</code></example>
    [Fact]
    public void Lookup_ValidIdBeforeDuplicate_ReportsSameErrorAsGetAll()
    {
        var discovery = Should.Throw<InvalidOperationException>(() => Enumeration.GetAll<DuplicateState>().ToArray());
        var lookup = Should.Throw<InvalidOperationException>(() => Enumeration.FromId<DuplicateState>(1));

        lookup.Message.ShouldBe(discovery.Message);
        lookup.Message.ShouldContain(nameof(DuplicateState));
        lookup.Message.ShouldContain("2");
        lookup.Message.ShouldContain(nameof(DuplicateState.First));
        lookup.Message.ShouldContain(nameof(DuplicateState.Second));
    }

    /// <summary>Observes protected ID and value changes on a readonly member field.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Lookup_ChangedReadonlyMemberIdAndValue_ResolvesCurrentValues</code></example>
    [Fact]
    public void Lookup_ChangedReadonlyMemberIdAndValue_ResolvesCurrentValues()
    {
        var sut = MutableState.Pending;
        Enumeration<int>.FromId<MutableState>(1).ShouldBeSameAs(sut);

        sut.Change(2, 20);

        Enumeration<int>.FromId<MutableState>(2).ShouldBeSameAs(sut);
        Enumeration<int>.FromValue<MutableState>(20).ShouldBeSameAs(sut);
        Should.Throw<InvalidOperationException>(() => Enumeration<int>.FromId<MutableState>(1));
    }

    /// <summary>Indexes a new member when a writable field is reassigned.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Lookup_ReplacedWritableMember_ResolvesReplacement</code></example>
    [Fact]
    public void Lookup_ReplacedWritableMember_ResolvesReplacement()
    {
        Enumeration.FromId<WritableState>(1).ShouldBeSameAs(WritableState.Current);

        var sut = new WritableState(2);
        WritableState.Current = sut;

        Enumeration.FromId<WritableState>(2).ShouldBeSameAs(sut);
    }

    /// <summary>Observes an ID changed on a member that subclasses the catalog type.</summary>
    /// <example><code>Enumeration.FromId&lt;PurchaseOrderStatus&gt;(2);</code></example>
    [Fact]
    public void Lookup_MutatedSubtypeMember_ResolvesCurrentId()
    {
        var sut = PolymorphicState.Member;
        Enumeration.FromId<PolymorphicState>(1).ShouldBeSameAs(sut);

        sut.ChangeId(2);

        Enumeration.FromId<PolymorphicState>(2).ShouldBeSameAs(sut);
        Enumeration.TryFromId<PolymorphicState>(1, out _).ShouldBeFalse();
    }

    /// <summary>Resolves and formats members with null IDs or values.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Lookup_NullIdAndValue_ResolvesDeclaredMember</code></example>
    [Fact]
    public void Lookup_NullIdAndValue_ResolvesDeclaredMember()
    {
        var sut = StringState.Missing;

        Enumeration<string, string>.FromId<StringState>(null).ShouldBeSameAs(sut);
        Enumeration<string, string>.FromValue<StringState>(null).ShouldBeSameAs(sut);
        sut.ToString().ShouldBeEmpty();
        (sut == StringState.Missing).ShouldBeTrue();
    }

    /// <summary>Orders null below a member and rejects different concrete types.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CompareTo_DifferentConcreteTypes_ThrowsArgumentException</code></example>
    [Fact]
    public void CompareTo_DifferentConcreteTypes_ThrowsArgumentException()
    {
        var sut = BasicState.Draft;

        Should.Throw<ArgumentException>(() => sut.CompareTo(OtherState.Draft));
        sut.CompareTo(null).ShouldBe(1);
    }

    /// <summary>Uses ordinal ordering for string IDs that culture-aware comparisons may equate.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CompareTo_StringIdentifiers_UsesOrdinalOrdering</code></example>
    [Fact]
    public void CompareTo_StringIdentifiers_UsesOrdinalOrdering()
    {
        var sut = StringState.Composed;

        sut.CompareTo(StringState.Decomposed).ShouldBe(string.CompareOrdinal(sut.Id, StringState.Decomposed.Id));
        sut.Equals(StringState.Decomposed).ShouldBeFalse();
    }

    /// <summary>Honors the legacy typed equality override after upcasts.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Equals_LegacyOverride_IsHonoredAcrossDispatchPaths</code></example>
    [Fact]
    public void Equals_LegacyOverride_IsHonoredAcrossDispatchPaths()
    {
        var sut = new OverrideState("original");
        var other = new OverrideState("different");
        Enumeration<int, string> left = sut;
        Enumeration<int, string> right = other;

        (sut == other).ShouldBeFalse();
        (left == right).ShouldBeFalse();
        left.Equals(right).ShouldBeFalse();
        object.Equals(sut, other).ShouldBeFalse();
        ((IEquatable<Enumeration>)sut).Equals(other).ShouldBeFalse();
    }

    /// <summary>Honors a fully generic equality override through the legacy variant and its base types.</summary>
    /// <example><code>Enumeration status = new GenericOverrideState("Draft");</code></example>
    [Theory]
    [InlineData("original", true)]
    [InlineData("different", false)]
    public void Equals_FullyGenericOverrideOnLegacyVariant_AgreesAcrossDispatchPaths(string value, bool expected)
    {
        Enumeration sut = new GenericOverrideState("original");
        Enumeration other = new GenericOverrideState(value);
        Enumeration<int, string> generic = sut;

        sut.Equals(other).ShouldBe(expected);
        generic.Equals((Enumeration<int, string>)other).ShouldBe(expected);
        (sut == other).ShouldBe(expected);
        object.Equals(sut, other).ShouldBe(expected);
        ((IEquatable<Enumeration>)sut).Equals(other).ShouldBe(expected);
    }

    /// <summary>Honors either typed equality hook on a single-generic enumeration.</summary>
    /// <example><code>Enumeration&lt;string&gt; status = new GenericValueOverrideState("Draft");</code></example>
    [Theory]
    [InlineData("original", true)]
    [InlineData("different", false)]
    public void Equals_OverridesOnSingleGenericVariant_AgreeAcrossDispatchPaths(string value, bool expected)
    {
        Enumeration<string>[] instances = [new GenericValueOverrideState("original"), new ValueOverrideState("original")];
        Enumeration<string>[] others = [new GenericValueOverrideState(value), new ValueOverrideState(value)];

        for (var index = 0; index < instances.Length; index++)
        {
            var sut = instances[index];
            var other = others[index];
            Enumeration<int, string> generic = sut;

            sut.Equals(other).ShouldBe(expected);
            generic.Equals((Enumeration<int, string>)other).ShouldBe(expected);
            (sut == other).ShouldBe(expected);
            object.Equals(sut, other).ShouldBe(expected);
            ((IEquatable<Enumeration<string>>)sut).Equals(other).ShouldBe(expected);
        }
    }

    /// <summary>Allows both equality overrides to call their base implementations without recursion.</summary>
    /// <example><code>Enumeration status = new BothOverridesState("Draft");</code></example>
    [Theory]
    [InlineData("original", true)]
    [InlineData("different", false)]
    public void Equals_BothHooksOverridden_BaseCallsComplete(string value, bool expected)
    {
        Enumeration sut = new BothOverridesState("original");
        Enumeration other = new BothOverridesState(value);
        Enumeration<int, string> generic = sut;

        sut.Equals(other).ShouldBe(expected);
        generic.Equals((Enumeration<int, string>)other).ShouldBe(expected);
        object.Equals(sut, other).ShouldBe(expected);
        ((IEquatable<Enumeration>)sut).Equals(other).ShouldBe(expected);
    }

    /// <summary>Keeps null entries at their original list positions.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ListJsonConverter_NullPosition_IsPreserved</code></example>
    [Fact]
    public void ListJsonConverter_NullPosition_IsPreserved()
    {
        var sut = new System.Text.Json.JsonSerializerOptions();
        sut.Converters.Add(new EnumerationListJsonConverter<BasicState>());

        var result = System.Text.Json.JsonSerializer.Deserialize<List<BasicState>>("[1,null,1]", sut);

        result.ShouldBe([BasicState.Draft, null, BasicState.Draft]);
    }

    /// <summary>Checks success, casing, and default outputs across the three lookup variants.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~TryLookup_HonorsEachVariantAndReturnsDefaultOnMiss</code></example>
    [Fact]
    public void TryLookup_HonorsEachVariantAndReturnsDefaultOnMiss()
    {
        Enumeration.TryFromValue<BasicState>("dRaFt", out var draft).ShouldBeTrue();
        draft.ShouldBeSameAs(BasicState.Draft);
        Enumeration.TryFromId<BasicState>(99, out draft).ShouldBeFalse();
        draft.ShouldBeNull();
        Enumeration<string>.TryFromId<CaseState>(1, out var item).ShouldBeTrue();
        item.ShouldBeSameAs(CaseState.First);
        Enumeration<string>.TryFromValue<CaseState>("draft", out item).ShouldBeFalse();
        item.ShouldBeNull();
        Enumeration<string>.TryFromValue<CaseState>("Draft", out item).ShouldBeTrue();
        item.ShouldBeSameAs(CaseState.First);
        Enumeration<Guid, int>.TryFromId<ConcurrentState>(ConcurrentId, out var concurrent).ShouldBeTrue();
        concurrent.ShouldBeSameAs(ConcurrentState.First);
        Enumeration<Guid, int>.TryFromValue<ConcurrentState>(99, out concurrent).ShouldBeFalse();
        concurrent.ShouldBeNull();
        Should.Throw<InvalidOperationException>(() => Enumeration.TryFromValue<DuplicateState>("Second", out _));
    }

    /// <summary>Resolves the complete declaration on concurrent first use after reentrant initialization.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Discovery_ConcurrentFirstUseAndReentrantInitialization_ResolveCompleteDeclaration</code></example>
    [Fact]
    public async Task Discovery_ConcurrentFirstUseAndReentrantInitialization_ResolveCompleteDeclaration()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
            Enumeration<Guid, int>.GetAll<ReentrantState>().ToArray())));

        results.ShouldAllBe(result => result.Length == 2 && ReferenceEquals(result[1], ReentrantState.Final));
        ReentrantState.DuringInitialization.ShouldBeSameAs(ReentrantState.Initial);
    }

    /// <summary>Round-trips non-comparable payloads and preserves reference nulls in containers.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~JsonConverters_SupportOpaquePayloadsAndPreserveReferenceNulls</code></example>
    [Fact]
    public void JsonConverters_SupportOpaquePayloadsAndPreserveReferenceNulls()
    {
        var sut = new System.Text.Json.JsonSerializerOptions();
        sut.Converters.Add(new EnumerationJsonConverter<StringState, string, string>());
        sut.Converters.Add(new EnumerationJsonConverter<OpaqueState, int, Payload>());
        sut.Converters.Add(new EnumerationCollectionJsonConverter<BasicState>());
        sut.Converters.Add(new EnumerationSetJsonConverter<BasicState>());

        System.Text.Json.JsonSerializer.Deserialize<OpaqueState>("1", sut).ShouldBeSameAs(OpaqueState.Ready);
        System.Text.Json.JsonSerializer.Serialize(OpaqueState.Ready, sut).ShouldBe("1");
        Should.Throw<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Serialize(StringState.Missing, sut));
        Should.Throw<InvalidOperationException>(() => System.Text.Json.JsonSerializer.Deserialize<OpaqueState>("99", sut));
        System.Text.Json.JsonSerializer.Deserialize<ICollection<BasicState>>("[1,null,2]", sut)
            .ShouldBe([BasicState.Draft, null, BasicState.Submitted]);
        System.Text.Json.JsonSerializer.Deserialize<HashSet<BasicState>>("[1,null,null]", sut)
            .ShouldBe([BasicState.Draft, null], ignoreOrder: true);
        System.Text.Json.JsonSerializer.Deserialize<ICollection<BasicState>>("null", sut).ShouldBeNull();
        System.Text.Json.JsonSerializer.Deserialize<ICollection<BasicState>>("[]", sut).ShouldBeEmpty();
    }

    /// <summary>Revalidates the readonly member assigned by an explicit static constructor.</summary>
    /// <example><code>Enumeration.FromId&lt;PurchaseOrderStatus&gt;(2);</code></example>
    [Fact]
    public void Discovery_ReenteredFromExplicitInitializer_ObservesFinalReadonlyAssignment()
    {
        var sut = ExplicitInitializerState.Current;

        ExplicitInitializerState.DuringInitialization.Id.ShouldBe(1);
        Enumeration.FromId<ExplicitInitializerState>(2).ShouldBeSameAs(sut);
        Enumeration.TryFromId<ExplicitInitializerState>(1, out _).ShouldBeFalse();
    }

    /// <summary>Validates duplicate IDs even if the preferred match follows the conflict.</summary>
    /// <example><code>Enumeration.GetAll&lt;PurchaseOrderStatus&gt;().ToArray();</code></example>
    [Fact]
    public void Lookup_ValidIdAfterDuplicate_ReportsSameErrorAsGetAll()
    {
        var sut = Should.Throw<InvalidOperationException>(() => Enumeration.GetAll<DuplicateFirstState>().ToArray());
        var lookup = Should.Throw<InvalidOperationException>(() => Enumeration.TryFromId<DuplicateFirstState>(3, out _));

        lookup.Message.ShouldBe(sut.Message);
        lookup.Message.ShouldContain(nameof(DuplicateFirstState.Other));
    }

    /// <summary>Discovers a declared field whose runtime value implements the requested interface.</summary>
    /// <example><code>Enumeration&lt;int, string&gt;.FromId&lt;IExampleStatus&gt;(1);</code></example>
    [Fact]
    public void Discovery_InterfaceCatalog_FindsMemberThroughBroaderFieldType()
    {
        var sut = Enumeration<int, string>.FromId<InterfaceState>(1);

        sut.ShouldBeSameAs(InterfaceState.Declared);
    }

    /// <summary>Checks live ID reads for a class that implements its own interface getter.</summary>
    /// <example><code>Enumeration&lt;int, string&gt;.TryFromId&lt;PurchaseOrderStatus&gt;(2, out _);</code></example>
    [Fact]
    public void Lookup_ReimplementedIdGetter_ObservesChanges()
    {
        var sut = ExternalIdState.Ready;
        Enumeration<int, string>.FromId<ExternalIdState>(1).ShouldBeSameAs(sut);

        sut.ChangeId(2);

        Enumeration<int, string>.FromId<ExternalIdState>(2).ShouldBeSameAs(sut);
        Enumeration<int, string>.TryFromId<ExternalIdState>(1, out _).ShouldBeFalse();
    }

    /// <summary>Preserves the behavior of an object override forwarding to the inherited typed overload.</summary>
    /// <example><code>object.Equals(first, second);</code></example>
    [Fact]
    public void Equality_ObjectOverrideCanForwardToTypedBase()
    {
        var sut = new ForwardingState();
        var legacy = BasicState.Draft;

        sut.Equals((object)legacy).ShouldBeFalse();
        ((IEquatable<Enumeration>)sut).Equals(legacy).ShouldBeFalse();
    }

    /// <summary>Preserves the default object shape and detached hydration for both known and unknown IDs.</summary>
    /// <example><code>JsonSerializer.Deserialize&lt;PurchaseOrderStatus&gt;(payload, DefaultJsonSerializerOptions.Create());</code></example>
    [Fact]
    public void ObjectJsonResolver_PreservesDetachedHydration()
    {
        var sut = DefaultJsonSerializerOptions.Create();
        var canonical = Fictional.Purchasing.PurchaseOrderStatus.Submitted;
        var json = System.Text.Json.JsonSerializer.Serialize(canonical, sut);

        var known = System.Text.Json.JsonSerializer.Deserialize<Fictional.Purchasing.PurchaseOrderStatus>(json, sut);
        known.ShouldBe(canonical);
        known.ShouldNotBeSameAs(canonical);
        known.Description.ShouldBe(canonical.Description);

        var unknown = System.Text.Json.JsonSerializer.Deserialize<Fictional.Purchasing.PurchaseOrderStatus>(
            """{"id":99,"value":"Unlisted","description":"An external lifecycle state."}""", sut);
        unknown.Id.ShouldBe(99);
        unknown.Value.ShouldBe("Unlisted");
        unknown.Description.ShouldBe("An external lifecycle state.");
        Enumeration.TryFromId<Fictional.Purchasing.PurchaseOrderStatus>(unknown.Id, out _).ShouldBeFalse();
    }

    /// <summary>Rejects IDs with an unsupported JSON scalar encoding.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ScalarJsonConverter_UnsupportedIdentifier_ThrowsJsonException</code></example>
    [Fact]
    public void ScalarJsonConverter_UnsupportedIdentifier_ThrowsJsonException()
    {
        var sut = new System.Text.Json.JsonSerializerOptions();
        sut.Converters.Add(new EnumerationJsonConverter<TimedState, TimeSpan, string>());

        Should.Throw<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Serialize(TimedState.Open, sut));
        Should.Throw<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Deserialize<TimedState>("0", sut));
    }

    private sealed class ExplicitInitializerState(int id) : Enumeration(id, "Current")
    {
        public static readonly ExplicitInitializerState Current = new(1);

        static ExplicitInitializerState()
        {
            DuringInitialization = Enumeration.FromId<ExplicitInitializerState>(1);
            Current = new(2);
        }

        public static ExplicitInitializerState DuringInitialization { get; }
    }

    private sealed class DuplicateFirstState(int id) : Enumeration(id, "Duplicate")
    {
        public static readonly DuplicateFirstState First = new(2);
        public static readonly DuplicateFirstState Other = new(2);
        public static readonly DuplicateFirstState Match = new(3);
    }

    private interface InterfaceState : IEnumeration<int, string>
    {
        public static readonly InterfaceStateBase Declared = new InterfaceStateMember();
    }

    private class InterfaceStateBase() : Enumeration(1, "Interface member");

    private sealed class InterfaceStateMember : InterfaceStateBase, InterfaceState;

    private sealed class ExternalIdState() : Enumeration<int, string>(0, "Ready"), IEnumeration<int, string>
    {
        private int externalId = 1;

        public static readonly ExternalIdState Ready = new();

        int IEnumeration<int, string>.Id => this.externalId;

        public void ChangeId(int id) => this.externalId = id;
    }

    private sealed class ForwardingState() : Enumeration<int, string>(1, "Forwarded")
    {
        public override bool Equals(object obj) => obj is Enumeration other ? base.Equals(other) : base.Equals(obj);

        public override int GetHashCode() => base.GetHashCode();
    }

    private sealed class TimedState(TimeSpan id) : Enumeration<TimeSpan, string>(id, "Open")
    {
        public static readonly TimedState Open = new(TimeSpan.Zero);
    }

    private static readonly Guid ConcurrentId = new("810c542d-735d-435a-900a-586f9cf45335");

    private sealed class CaseState(int id) : Enumeration<string>(id, "Draft")
    {
        public static readonly CaseState First = new(1);
        public static readonly CaseState Second = new(2);
    }

    private sealed class ConcurrentState(Guid id) : Enumeration<Guid, int>(id, 1)
    {
        public static readonly ConcurrentState First = new(ConcurrentId);
    }

    private sealed class ReentrantState(Guid id) : Enumeration<Guid, int>(id, 1)
    {
        public static readonly ReentrantState Initial = new(ConcurrentId);

        internal static ReentrantState DuringInitialization { get; } =
            Enumeration<Guid, int>.FromId<ReentrantState>(ConcurrentId);

        public static readonly ReentrantState Final = new(Guid.Empty);
    }

    private sealed record Payload(string Name);

    private sealed class OpaqueState(int id, Payload value) : Enumeration<int, Payload>(id, value)
    {
        public static readonly OpaqueState Ready = new(1, new("Ready"));
    }

    private sealed class BasicState(int id, string value) : Enumeration(id, value)
    {
        public const int Extra = 0;
        public static readonly object Metadata = new object();
        public static readonly BasicState Missing = null;
        public static readonly BasicState Draft = new(1, "Draft");
        public static readonly BasicState Alias = Draft;
        public static readonly BasicState Submitted = new(2, "Submitted");
    }

    private sealed class OtherState(int id, string value) : Enumeration(id, value)
    {
        public static readonly OtherState Draft = new(1, "Draft");
    }

    private sealed class DuplicateState(int id, string value) : Enumeration(id, value)
    {
        public static readonly DuplicateState Valid = new(1, "Valid");
        public static readonly DuplicateState First = new(2, "First");
        public static readonly DuplicateState Second = new(2, "Second");
    }

    private class MutableState(int id, int value) : Enumeration<int>(id, value)
    {
        public static readonly MutableState Pending = new(1, 10);

        public void Change(int id, int value)
        {
            this.Id = id;
            this.Value = value;
        }
    }

    private class PolymorphicState(int id) : Enumeration(id, "Current")
    {
        public static readonly PolymorphicState Member = new DerivedState();

        public void ChangeId(int id) => this.Id = id;

        private sealed class DerivedState() : PolymorphicState(1);
    }

    private sealed class WritableState(int id) : Enumeration(id, "Current")
    {
        public static WritableState Current = new(1);
    }

    private sealed class StringState(string id, string value) : Enumeration<string, string>(id, value)
    {
        public static readonly StringState Missing = new(null, null);
        public static readonly StringState Composed = new("\u00e9", "Composed");
        public static readonly StringState Decomposed = new("e\u0301", "Decomposed");
    }

    private sealed class OverrideState(string value) : Enumeration(1, value)
    {
        public override bool Equals(Enumeration other) => base.Equals(other) && this.Value == other.Value;
    }

    private class GenericOverrideState(string value) : Enumeration(1, value)
    {
        public override bool Equals(Enumeration<int, string> other) => base.Equals(other) && this.Value == other.Value;

        public override int GetHashCode() => HashCode.Combine(base.GetHashCode(), this.Value);
    }

    private sealed class BothOverridesState(string value) : GenericOverrideState(value)
    {
        public override bool Equals(Enumeration other) => base.Equals(other) && this.Value == other.Value;
    }

    private sealed class GenericValueOverrideState(string value) : Enumeration<string>(1, value)
    {
        public override bool Equals(Enumeration<int, string> other) => base.Equals(other) && this.Value == other.Value;

        public override int GetHashCode() => HashCode.Combine(base.GetHashCode(), this.Value);
    }

    private sealed class ValueOverrideState(string value) : Enumeration<string>(1, value)
    {
        public override bool Equals(Enumeration<string> other) => base.Equals(other) && this.Value == other.Value;
    }
}
