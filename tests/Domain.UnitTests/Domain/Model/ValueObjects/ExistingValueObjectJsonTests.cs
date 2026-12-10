// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

using System.Text.Json;
using System.Text.Json.Serialization;
using BridgingIT.DevKit.Domain.Model;

/// <summary>Verifies JSON reconstruction for the original value-object building blocks.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ExistingValueObjectJsonTests</code></example>
public class ExistingValueObjectJsonTests
{
    /// <summary>Restores currencies, money, and decimal subclasses with default or explicitly registered options.</summary>
    /// <example><code>var restored = JsonSerializer.Deserialize&lt;Money&gt;(json, options);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RoundTrip_MonetaryValues_PreservesAmountsCurrenciesAndWireShapes(bool useDefaults)
    {
        var sut = CreateOptions(useDefaults);
        var currency = Currency.Euro;
        var money = Money.Create(-123.4567890123456789m, currency);
        var price = UnitPrice.Create(12.50m).Value;

        var currencyJson = JsonSerializer.SerializeToElement(currency, sut);
        var moneyJson = JsonSerializer.SerializeToElement(money, sut);
        var restored = RoundTrip(money, sut);

        currencyJson.GetProperty("code").GetString().ShouldBe("EUR");
        currencyJson.GetProperty("symbol").GetString().ShouldBe("€");
        moneyJson.GetProperty("currency").GetProperty("symbol").GetString().ShouldBe("€");
        moneyJson.GetProperty("amount").GetDecimal().ShouldBe(money.Amount);
        RoundTrip(currency, sut).ShouldBe(currency);
        restored.Amount.ShouldBe(money.Amount);
        restored.Currency.ShouldBe(currency);
        restored.GetHashCode().ShouldBe(money.GetHashCode());
        RoundTrip(Money.Zero(Currency.UsDollar), sut).IsZero().ShouldBeTrue();
        RoundTrip(price, sut).Amount.ShouldBe(price.Amount);
    }

    /// <summary>Rejects invalid or incomplete monetary payloads before constructing a value object.</summary>
    /// <example><code>JsonSerializer.Deserialize&lt;Currency&gt;("{\"code\":\"INVALID\"}", options);</code></example>
    [Theory]
    [InlineData(typeof(Currency), "{}")]
    [InlineData(typeof(Currency), "{\"code\":null}")]
    [InlineData(typeof(Currency), "{\"code\":\"INVALID\"}")]
    [InlineData(typeof(Currency), "{\"code\":\"eur\"}")]
    [InlineData(typeof(Money), "{}")]
    [InlineData(typeof(Money), "{\"amount\":12.5}")]
    [InlineData(typeof(Money), "{\"currency\":{\"code\":\"EUR\"}}")]
    [InlineData(typeof(Money), "{\"amount\":12.5,\"currency\":null}")]
    [InlineData(typeof(Money), "{\"amount\":12.5,\"currency\":{\"code\":\"INVALID\"}}")]
    [InlineData(typeof(UnitPrice), "{\"amount\":-1}")]
    [InlineData(typeof(UnitPrice), "{}")]
    public void Deserialize_InvalidMonetaryValues_ThrowsJsonException(Type type, string json)
    {
        var sut = DefaultJsonSerializerOptions.Create();

        Should.Throw<JsonException>(() => JsonSerializer.Deserialize(json, type, sut));
    }

    /// <summary>Resolves both legacy enumeration families to declared members and retains their object shapes.</summary>
    /// <example><code>var status = JsonSerializer.Deserialize&lt;AnotherStubEnumValueObject&gt;(json, options);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RoundTrip_EnumerationValueObjects_ResolvesCanonicalMembers(bool useDefaults)
    {
        var sut = CreateOptions(useDefaults);
        var keyed = AnotherStubEnumValueObject.One;

        RoundTrip(StubEnumerationValueObject.One, sut).ShouldBeSameAs(StubEnumerationValueObject.One);
        RoundTrip(keyed, sut).ShouldBeSameAs(keyed);
        var json = JsonSerializer.SerializeToElement(keyed, sut);
        json.GetProperty("key").GetInt64().ShouldBe(keyed.Key);
        json.GetProperty("name").GetString().ShouldBe(keyed.Name);
        JsonSerializer.Deserialize<AnotherStubEnumValueObject>("{\"key\":1,\"name\":\"Altered\"}", sut)
            .ShouldBeSameAs(keyed);
    }

    /// <summary>Rejects undeclared, missing, null, and wrongly typed legacy enumeration keys.</summary>
    /// <example><code>JsonSerializer.Deserialize&lt;StubEnumerationValueObject&gt;(json, options);</code></example>
    [Theory]
    [InlineData(typeof(StubEnumerationValueObject), "{}")]
    [InlineData(typeof(StubEnumerationValueObject), "{\"key\":null}")]
    [InlineData(typeof(StubEnumerationValueObject), "{\"key\":\"Unknown\"}")]
    [InlineData(typeof(AnotherStubEnumValueObject), "{}")]
    [InlineData(typeof(AnotherStubEnumValueObject), "{\"key\":null}")]
    [InlineData(typeof(AnotherStubEnumValueObject), "{\"key\":99,\"name\":\"Unknown\"}")]
    [InlineData(typeof(AnotherStubEnumValueObject), "{\"key\":\"one\"}")]
    public void Deserialize_InvalidEnumerationKeys_ThrowsJsonException(Type type, string json)
    {
        var sut = DefaultJsonSerializerOptions.Create();

        Should.Throw<JsonException>(() => JsonSerializer.Deserialize(json, type, sut));
    }

    /// <summary>Supports explicit factory contracts on multi-component and comparable value objects.</summary>
    /// <example><code>var restored = JsonSerializer.Deserialize&lt;ShippingAddress&gt;(json, options);</code></example>
    [Fact]
    public void RoundTrip_CustomBaseTypes_UsesTheirFactoriesAndEquality()
    {
        var sut = DefaultJsonSerializerOptions.Create();
        var address = ShippingAddress.Create(" Main Street ", " 12345 ").Value;
        var days = TransitDays.Create(3).Value;

        RoundTrip(address, sut).ShouldBe(address);
        RoundTrip(days, sut).CompareTo(days).ShouldBe(0);
        JsonSerializer.Deserialize<ShippingAddress>("{\"street\":\" Main Street \",\"postalCode\":\" 12345 \"}", sut)
            .Street.ShouldBe("Main Street");
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<ShippingAddress>("{\"street\":\"\",\"postalCode\":\"12345\"}", sut));
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<TransitDays>("{\"days\":-1}", sut));
    }

    /// <summary>Preserves nested values and null positions through both stream deserialization overloads.</summary>
    /// <example><code>var restored = serializer.Deserialize&lt;PriceSnapshot&gt;(stream);</code></example>
    [Fact]
    public void RoundTrip_StreamSnapshot_PreservesNestedValuesAndNullPositions()
    {
        ISerializer sut = new SystemTextJsonSerializer();
        var model = new PriceSnapshot(Money.Create(12.50m, Currency.Euro), UnitPrice.Create(1m).Value,
            [Currency.Euro, null, Currency.UsDollar], AnotherStubEnumValueObject.Two);
        using var stream = new MemoryStream();

        sut.Serialize(model, stream);
        var generic = sut.Deserialize<PriceSnapshot>(stream);
        var runtime = (PriceSnapshot)sut.Deserialize(stream, typeof(PriceSnapshot));

        foreach (var restored in new[] { generic, runtime })
        {
            restored.Total.ShouldBe(model.Total);
            restored.UnitPrice.ShouldBe(model.UnitPrice);
            restored.Currencies.ShouldBe(model.Currencies);
            restored.Category.ShouldBeSameAs(model.Category);
        }

        var options = DefaultJsonSerializerOptions.Create();
        JsonSerializer.Deserialize<Money>("null", options).ShouldBeNull();
        JsonSerializer.Deserialize<Currency>("null", options).ShouldBeNull();
        JsonSerializer.Deserialize<UnitPrice>("null", options).ShouldBeNull();
        JsonSerializer.Deserialize<StubEnumerationValueObject>("null", options).ShouldBeNull();
        JsonSerializer.Deserialize<AnotherStubEnumValueObject>("null", options).ShouldBeNull();
    }

    private static JsonSerializerOptions CreateOptions(bool useDefaults) => useDefaults
        ? DefaultJsonSerializerOptions.Create()
        : new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new FactoryJsonConverterFactory() } };

    private static T RoundTrip<T>(T value, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, options), options);

    /// <summary>Combines the original monetary and enumeration building blocks in a payload.</summary>
    /// <example><code>var snapshot = new PriceSnapshot(money, price, [Currency.Euro], category);</code></example>
    public sealed record PriceSnapshot(Money Total, UnitPrice UnitPrice, IReadOnlyList<Currency> Currencies, AnotherStubEnumValueObject Category);

    /// <summary>Validates a nonnegative amount through a private-constructor decimal subtype.</summary>
    /// <example><code>var price = UnitPrice.Create(12.50m);</code></example>
    public sealed class UnitPrice : DecimalValueObject
    {
        private UnitPrice(decimal amount) : base(amount) { }

        /// <summary>Creates a unit price from a nonnegative decimal amount.</summary>
        /// <example><code>var price = UnitPrice.Create(12.50m);</code></example>
        public static Result<UnitPrice> Create(decimal amount) => amount < 0
            ? Result<UnitPrice>.Failure("A price must be nonnegative.")
            : Result<UnitPrice>.Success(new UnitPrice(amount));
    }

    /// <summary>Shows an explicit multi-component factory contract on the general value-object base.</summary>
    /// <example><code>var address = ShippingAddress.Create("Main Street", "12345");</code></example>
    [JsonFactory(nameof(Street), nameof(PostalCode))]
    public sealed class ShippingAddress : ValueObject
    {
        private ShippingAddress(string street, string postalCode) => (this.Street, this.PostalCode) = (street, postalCode);

        /// <summary>Gets the normalized street name.</summary>
        /// <example><code>var street = address.Street;</code></example>
        public string Street { get; }

        /// <summary>Gets the normalized postal code.</summary>
        /// <example><code>var postalCode = address.PostalCode;</code></example>
        public string PostalCode { get; }

        /// <summary>Creates an address with both required components.</summary>
        /// <example><code>var address = ShippingAddress.Create(" Main Street ", "12345");</code></example>
        public static Result<ShippingAddress> Create(string street, string postalCode) =>
            string.IsNullOrWhiteSpace(street) || string.IsNullOrWhiteSpace(postalCode)
                ? Result<ShippingAddress>.Failure("Supply a street and postal code.")
                : Result<ShippingAddress>.Success(new ShippingAddress(street.Trim(), postalCode.Trim()));

        /// <inheritdoc/>
        protected override IEnumerable<object> GetAtomicValues() => [this.Street, this.PostalCode];
    }

    /// <summary>Shows an explicit factory contract on the general comparable value-object base.</summary>
    /// <example><code>var days = TransitDays.Create(3);</code></example>
    [JsonFactory(nameof(Days))]
    public sealed class TransitDays : ComparableValueObject
    {
        private TransitDays(int days) => this.Days = days;

        /// <summary>Gets the validated number of transit days.</summary>
        /// <example><code>var days = transit.Days;</code></example>
        public int Days { get; }

        /// <summary>Creates a nonnegative transit duration.</summary>
        /// <example><code>var days = TransitDays.Create(3);</code></example>
        public static Result<TransitDays> Create(int days) => days < 0
            ? Result<TransitDays>.Failure("Transit days must be nonnegative.")
            : Result<TransitDays>.Success(new TransitDays(days));

        /// <inheritdoc/>
        protected override IEnumerable<object> GetAtomicValues() => [this.Days];

        /// <inheritdoc/>
        protected override IEnumerable<IComparable> GetComparableAtomicValues() => [this.Days];
    }
}
