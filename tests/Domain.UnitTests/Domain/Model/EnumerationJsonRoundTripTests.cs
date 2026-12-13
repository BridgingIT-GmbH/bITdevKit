// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Verifies both smart-enumeration wire formats for every supported scalar identifier type.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~EnumerationJsonRoundTripTests</code></example>
public class EnumerationJsonRoundTripTests
{
    private static readonly IReadOnlyDictionary<Type, object> Identifiers = new Dictionary<Type, object>
    {
        [typeof(bool)] = true,
        [typeof(byte)] = byte.MaxValue,
        [typeof(sbyte)] = sbyte.MinValue,
        [typeof(char)] = 'Z',
        [typeof(short)] = short.MinValue,
        [typeof(ushort)] = ushort.MaxValue,
        [typeof(int)] = int.MaxValue,
        [typeof(uint)] = uint.MaxValue,
        [typeof(long)] = long.MinValue,
        [typeof(ulong)] = ulong.MaxValue,
        [typeof(float)] = -1.25f,
        [typeof(double)] = 123.45678901234567d,
        [typeof(decimal)] = 123.4567890123456789m,
        [typeof(string)] = "SKU-\"2048\"-\u00e9",
        [typeof(Guid)] = Guid.Parse("c5c6e8df-279d-4c53-8222-c1733a6cd924"),
        [typeof(DateTime)] = new DateTime(2026, 12, 9, 14, 30, 0, DateTimeKind.Utc).AddTicks(1234567),
        [typeof(DateTimeOffset)] = new DateTimeOffset(2026, 12, 9, 14, 30, 0, TimeSpan.FromHours(2)).AddTicks(1234567)
    };

    /// <summary>Supplies every supported identifier type with both object and scalar wire formats.</summary>
    /// <example><code>var cases = SupportedIdentifiers();</code></example>
    public static IEnumerable<object[]> SupportedIdentifiers() =>
        Identifiers.Keys.SelectMany(type => new[] { new object[] { type, false }, new object[] { type, true } });

    /// <summary>Preserves IDs and metadata in object form and resolves scalar IDs to their canonical instances.</summary>
    /// <example><code>var member = JsonSerializer.Deserialize&lt;OrderStatus&gt;(json, options);</code></example>
    [Theory]
    [MemberData(nameof(SupportedIdentifiers))]
    public void RoundTrip_SupportedIdentifiers_PreservesMembers(Type idType, bool scalar)
    {
        var memberType = typeof(ScalarState<>).MakeGenericType(idType);
        var member = memberType.GetField(nameof(ScalarState<int>.Ready)).GetValue(null);
        var sut = DefaultJsonSerializerOptions.Create();
        if (scalar)
        {
            var converter = typeof(EnumerationJsonConverter<,,>).MakeGenericType(memberType, idType, typeof(string));
            sut.Converters.Add((JsonConverter)Activator.CreateInstance(converter));
        }

        var json = JsonSerializer.Serialize(member, memberType, sut);
        var restored = JsonSerializer.Deserialize(json, memberType, sut);

        restored.ShouldNotBeNull();
        memberType.GetProperty("Id").GetValue(restored).ShouldBe(Identifiers[idType]);
        memberType.GetProperty("Value").GetValue(restored).ShouldBe("Ready");
        if (scalar)
        {
            restored.ShouldBeSameAs(member);
        }
        else
        {
            restored.ShouldNotBeSameAs(member);
            memberType.GetProperty(nameof(ScalarState<int>.Description)).GetValue(restored).ShouldBe("Ready for processing.");
        }
    }

    private sealed class ScalarState<TId> : Enumeration<TId, string>
        where TId : IComparable
    {
        public static readonly ScalarState<TId> Ready = new((TId)Identifiers[typeof(TId)]);

        private ScalarState() { }

        private ScalarState(TId id) : base(id, "Ready") => this.Description = "Ready for processing.";

        public string Description { get; private set; }
    }
}
