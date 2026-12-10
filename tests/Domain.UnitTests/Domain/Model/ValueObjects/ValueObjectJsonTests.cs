// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

using System.Text.Json;
using System.Text.Json.Serialization;
using BridgingIT.DevKit.Domain.Model;
using Fictional.Catalog;
using Fictional.Inventory;
using Fictional.Purchasing;

/// <summary>Exercises JSON reconstruction through the value objects' validating factories.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ValueObjectJsonTests</code></example>
public class ValueObjectJsonTests
{
    /// <summary>Restores scalar values, normalization, ranges, and lists with default or explicitly registered options.</summary>
    /// <example><code>JsonSerializer.Deserialize&lt;OrderedQuantity&gt;(json, options);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RoundTrip_ValidValues_PreservesValuesAndWireShapes(bool useDefaults)
    {
        var options = CreateOptions(useDefaults);
        var quantity = OrderedQuantity.Create(2).Value;
        var address = SupplierEmailAddress.Create(" Buyer@Supplier.Example ").Value;
        var range = InclusiveRange<StockOnHand>.Create(StockOnHand.Create(0).Value, StockOnHand.Create(5).Value).Value;
        var entries = NonEmptyList<OrderedQuantity>.Create([quantity, quantity]).Value;

        JsonSerializer.SerializeToElement(quantity, options).GetProperty("value").GetInt32().ShouldBe(2);
        JsonSerializer.SerializeToElement(range, options).GetProperty("min").GetProperty("value").GetInt32().ShouldBe(0);
        JsonSerializer.SerializeToElement(entries, options).ValueKind.ShouldBe(JsonValueKind.Array);
        RoundTrip(quantity, options).ShouldBe(quantity);
        RoundTrip(address, options).Value.ShouldBe("buyer@supplier.example");
        RoundTrip(range, options).ShouldBe(range);
        RoundTrip(entries, options).ShouldBe(entries);
    }

    /// <summary>Restores nested arrays, dictionary values, singleton collections, and optional null values.</summary>
    /// <example><code>var restored = JsonSerializer.Deserialize&lt;ValueObjectSnapshot&gt;(json, options);</code></example>
    [Fact]
    public void RoundTrip_NestedModel_PreservesCollectionsAndNullPositions()
    {
        var options = DefaultJsonSerializerOptions.Create();
        var quantity = OrderedQuantity.Create(2).Value;
        var point = InclusiveRange<int>.Create(3, 3).Value;
        var sut = new ValueObjectSnapshot(
            quantity, null,
            NonEmptyList<OrderedQuantity>.Create([null, quantity, null]).Value,
            [null, quantity],
            new Dictionary<string, InclusiveRange<int>> { ["point"] = point, ["optional"] = null });

        var restored = RoundTrip(sut, options);

        restored.Quantity.ShouldBe(quantity);
        restored.Contact.ShouldBeNull();
        restored.Receipt.ShouldBe(sut.Receipt);
        restored.Quantities.ShouldBe(sut.Quantities);
        restored.Limits["point"].ShouldBe(point);
        restored.Limits["optional"].ShouldBeNull();
        RoundTrip(NonEmptyList<string>.Create([null]).Value, options).ShouldHaveSingleItem().ShouldBeNull();
        JsonSerializer.Deserialize<OrderedQuantity>("null", options).ShouldBeNull();
        JsonSerializer.Deserialize<InclusiveRange<int>>("null", options).ShouldBeNull();
        JsonSerializer.Deserialize<NonEmptyList<int>>("null", options).ShouldBeNull();
    }

    /// <summary>Restores complete purchasing and inventory aggregates and continues their business operations.</summary>
    /// <example><code>var restored = JsonSerializer.Deserialize&lt;PurchaseOrder&gt;(json, options);</code></example>
    [Fact]
    public void RoundTrip_ReferenceAggregates_PreservesLinesReferencesAndBalances()
    {
        var options = DefaultJsonSerializerOptions.Create();
        var item = CatalogItem.Register(CatalogItemId.Create("CAT-1024"), Sku.Create("SKU-1024").Value, "Packing tape").Value;
        var supplier = Supplier.Register(SupplierId.Create("SUP-2048"), "Harbor Supplies", 100m).Value;
        var order = PurchaseOrder.CreateDraft(PurchaseOrderId.Create(Guid.NewGuid()), supplier.Id).Value;
        var lineId = PurchaseOrderLineId.Create(Guid.NewGuid());
        order.ReplaceLines([new(lineId, item.Id, 2, 12.50m)]).IsSuccess.ShouldBeTrue();
        order.Submit().IsSuccess.ShouldBeTrue();
        order.Approve().IsSuccess.ShouldBeTrue();
        order.Receive(lineId, 1).IsSuccess.ShouldBeTrue();
        var stock = Stock.Register(StockId.Create(Guid.NewGuid()), item.Id).Value;
        stock.RecordCount(3).IsSuccess.ShouldBeTrue();

        var sut = RoundTrip(order, options);
        var restoredSupplier = RoundTrip(supplier, options);
        var restoredItem = RoundTrip(item, options);
        var restoredStock = RoundTrip(stock, options);

        restoredSupplier.Name.ShouldBe(supplier.Name);
        restoredItem.Sku.ShouldBe(item.Sku);
        sut.Id.ShouldBe(order.Id);
        sut.SupplierId.ShouldBe(supplier.Id);
        sut.Status.ShouldBe(PurchaseOrderStatus.PartiallyReceived);
        sut.Status.Description.ShouldBe(order.Status.Description);
        var line = sut.Lines.ShouldHaveSingleItem();
        line.Id.ShouldBe(lineId);
        line.CatalogItemId.ShouldBe(item.Id);
        line.Quantity.Value.ShouldBe(2);
        line.UnitPriceEur.ShouldBe(12.50m);
        line.RemainingUnits.ShouldBe(1);
        sut.DomainEvents.GetAll().ShouldBeEmpty();
        sut.Receive(lineId, 1).IsSuccess.ShouldBeTrue();
        sut.Status.ShouldBe(PurchaseOrderStatus.Received);
        restoredSupplier.Terms.ShouldBe(supplier.Terms);
        restoredSupplier.ChangeLimit(250m).IsSuccess.ShouldBeTrue();
        restoredItem.Id.ShouldBe(item.Id);
        restoredItem.Name.ShouldBe(item.Name);
        restoredStock.CatalogItemId.ShouldBe(item.Id);
        restoredStock.OnHand.Value.ShouldBe(3);
    }

    /// <summary>Rejects missing, invalid, and wrongly typed scalar inputs.</summary>
    /// <example><code>JsonSerializer.Deserialize&lt;OrderedQuantity&gt;("{\"value\":0}", options);</code></example>
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"value\":0}")]
    [InlineData("{\"value\":-1}")]
    [InlineData("{\"value\":null}")]
    [InlineData("{\"value\":\"two\"}")]
    [InlineData("[]")]
    [InlineData("2")]
    public void Deserialize_InvalidScalar_ThrowsJsonException(string json)
    {
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<OrderedQuantity>(json, DefaultJsonSerializerOptions.Create()));
    }

    /// <summary>Rejects reversed ranges, missing bounds, and invalid nested stock values.</summary>
    /// <example><code>JsonSerializer.Deserialize&lt;InclusiveRange&lt;int&gt;&gt;(json, options);</code></example>
    [Theory]
    [InlineData("{\"min\":5,\"max\":1}")]
    [InlineData("{\"min\":1}")]
    [InlineData("{\"max\":5}")]
    [InlineData("{\"min\":null,\"max\":5}")]
    [InlineData("[]")]
    public void Deserialize_InvalidRange_ThrowsJsonException(string json)
    {
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<InclusiveRange<int>>(json, DefaultJsonSerializerOptions.Create()));
    }

    /// <summary>Rejects empty lists, invalid elements, and non-array payloads.</summary>
    /// <example><code>JsonSerializer.Deserialize&lt;NonEmptyList&lt;OrderedQuantity&gt;&gt;("[]", options);</code></example>
    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("[{\"value\":0}]")]
    [InlineData("[{\"value\":2},{\"value\":-1}]")]
    public void Deserialize_InvalidList_ThrowsJsonException(string json)
    {
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<NonEmptyList<OrderedQuantity>>(json, DefaultJsonSerializerOptions.Create()));
    }

    /// <summary>Uses the factories to normalize addresses and report validation failures.</summary>
    /// <example><code>var address = JsonSerializer.Deserialize&lt;SupplierEmailAddress&gt;(json, options);</code></example>
    [Fact]
    public void Deserialize_FactoryValidation_NormalizesAndPreservesFailureMessages()
    {
        var options = DefaultJsonSerializerOptions.Create();
        var json = JsonSerializer.Serialize(new { value = " Buyer@Supplier.Example " });
        JsonSerializer.Deserialize<SupplierEmailAddress>(json, options).Value.ShouldBe("buyer@supplier.example");
        var error = Should.Throw<JsonException>(() => JsonSerializer.Deserialize<OrderedQuantity>("{\"value\":0}", options));
        error.Message.ShouldContain("Quantity must be positive.");
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<SupplierEmailAddress>("{\"value\":\"bad\"}", options));
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<InclusiveRange<StockOnHand>>(
            "{\"min\":{\"value\":-1},\"max\":{\"value\":5}}", options));
    }

    /// <summary>Honors JSON property naming, case sensitivity, unknown-member settings, and number handling.</summary>
    /// <example><code>var options = DefaultJsonSerializerOptions.Create();</code></example>
    [Fact]
    public void Deserialize_JsonOptions_UsesConfiguredNamesAndValidation()
    {
        var options = DefaultJsonSerializerOptions.Create();
        JsonSerializer.Deserialize<OrderedQuantity>("{\"VALUE\":2,\"extra\":true}", options).Value.ShouldBe(2);
        options = DefaultJsonSerializerOptions.Create(options =>
        {
            options.PropertyNameCaseInsensitive = false;
            options.PropertyNamingPolicy = null;
            options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
            options.NumberHandling = JsonNumberHandling.AllowReadingFromString;
        });
        JsonSerializer.Deserialize<OrderedQuantity>("{\"Value\":\"2\"}", options).Value.ShouldBe(2);
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<OrderedQuantity>("{\"value\":2}", options));
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<OrderedQuantity>("{\"Value\":2,\"extra\":true}", options));
    }

    /// <summary>Supports nullable scalars, direct factory return values, throwing factories, and public constructors.</summary>
    /// <example><code>var text = JsonSerializer.Deserialize&lt;NullableText&gt;(json, options);</code></example>
    [Fact]
    public void RoundTrip_FactoryVariations_UsesTheirReconstructionContracts()
    {
        var options = DefaultJsonSerializerOptions.Create();
        var optional = NullableText.Create(null).Value;
        JsonSerializer.SerializeToElement(optional, options).GetProperty("value").ValueKind.ShouldBe(JsonValueKind.Null);
        RoundTrip(optional, options).Value.ShouldBeNull();
        RoundTrip(StrictCode.Create("SKU-1"), options).Value.ShouldBe("SKU-1");
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<StrictCode>("{\"value\":\" \"}", options));
        RoundTrip(new ConstructorQuantity(2), options).Value.ShouldBe(2);
    }

    /// <summary>Restores dates, identifiers, decimals, and nullable scalar values without losing their types.</summary>
    /// <example><code>var restored = JsonSerializer.Deserialize&lt;ScalarValue&lt;Guid&gt;&gt;(json, options);</code></example>
    [Fact]
    public void RoundTrip_ScalarTypes_PreservesTheirValues()
    {
        var options = DefaultJsonSerializerOptions.Create();
        var id = Guid.NewGuid();
        var date = new DateOnly(2026, 12, 9);
        var timestamp = new DateTimeOffset(2026, 12, 9, 14, 30, 0, TimeSpan.FromHours(2));

        RoundTrip(ScalarValue<Guid>.Create(id).Value, options).Value.ShouldBe(id);
        RoundTrip(ScalarValue<DateOnly>.Create(date).Value, options).Value.ShouldBe(date);
        RoundTrip(ScalarValue<DateTimeOffset>.Create(timestamp).Value, options).Value.ShouldBe(timestamp);
        RoundTrip(ScalarValue<decimal>.Create(123.4567890123456789m).Value, options).Value.ShouldBe(123.4567890123456789m);
        RoundTrip(ScalarValue<bool>.Create(false).Value, options).Value.ShouldBeFalse();
        RoundTrip(ScalarValue<int?>.Create(null).Value, options).Value.ShouldBeNull();
        RoundTrip(ScalarValue<int?>.Create(0).Value, options).Value.ShouldBe(0);
        RoundTrip(InclusiveRange<DateOnly>.Create(date, date.AddDays(7)).Value, options).Max.ShouldBe(date.AddDays(7));
        RoundTrip(InclusiveRange<decimal>.Create(12.50m, 12.50m).Value, options).Min.ShouldBe(12.50m);
    }

    /// <summary>Uses the default stream serializer for nested factory-backed values.</summary>
    /// <example><code>var restored = serializer.Deserialize&lt;NonEmptyList&lt;OrderedQuantity&gt;&gt;(stream);</code></example>
    [Fact]
    public void RoundTrip_StreamValueObjects_PreservesNestedValues()
    {
        ISerializer sut = new SystemTextJsonSerializer();
        var quantities = NonEmptyList<OrderedQuantity>.Create([OrderedQuantity.Create(2).Value]).Value;
        using var stream = new MemoryStream();

        sut.Serialize(quantities, stream);
        var restored = sut.Deserialize<NonEmptyList<OrderedQuantity>>(stream);

        restored.ShouldBe(quantities);
    }

    /// <summary>Writes result payloads with the factory wire format and restores their value separately.</summary>
    /// <example><code>var restored = document.RootElement.GetProperty("value").Deserialize&lt;OrderedQuantity&gt;(options);</code></example>
    [Fact]
    public void Serialize_ResultPayload_RestoresItsNestedValues()
    {
        ISerializer sut = new SystemTextJsonSerializer();
        var quantities = NonEmptyList<OrderedQuantity>.Create([OrderedQuantity.Create(2).Value]).Value;
        var result = Result<NonEmptyList<OrderedQuantity>>.Success(quantities).WithMessage("Ready");
        using var stream = new MemoryStream();

        sut.Serialize(result, stream);
        using var document = JsonDocument.Parse(stream.ToArray());
        var restored = document.RootElement.GetProperty("value")
            .Deserialize<NonEmptyList<OrderedQuantity>>(DefaultJsonSerializerOptions.Create());

        document.RootElement.GetProperty("isSuccess").GetBoolean().ShouldBeTrue();
        document.RootElement.GetProperty("messages")[0].GetString().ShouldBe("Ready");
        restored.ShouldBe(quantities);
    }

    private static JsonSerializerOptions CreateOptions(bool useDefaults) => useDefaults
        ? DefaultJsonSerializerOptions.Create()
        : new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new FactoryJsonConverterFactory() }
        };

    private static T RoundTrip<T>(T value, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, options), options);

    /// <summary>Combines the immutable model types in a JSON payload.</summary>
    /// <example><code>var restored = JsonSerializer.Deserialize&lt;ValueObjectSnapshot&gt;(json, options);</code></example>
    public sealed record ValueObjectSnapshot(
        OrderedQuantity Quantity,
        SupplierEmailAddress Contact,
        NonEmptyList<OrderedQuantity> Receipt,
        IReadOnlyList<OrderedQuantity> Quantities,
        Dictionary<string, InclusiveRange<int>> Limits);

    /// <summary>Stores an optional scalar while retaining the presence of the value object itself.</summary>
    /// <example><code>var text = NullableText.Create(null).Value;</code></example>
    public sealed class NullableText : SingleValueObject<string>
    {
        private NullableText(string value) : base(value) { }

        /// <summary>Creates a value object whose scalar can be null.</summary>
        /// <example><code>var text = NullableText.Create(null);</code></example>
        public static Result<NullableText> Create(string value) => Result<NullableText>.Success(new NullableText(value));
    }

    /// <summary>Uses a direct-return factory with exception-based validation.</summary>
    /// <example><code>var code = StrictCode.Create("SKU-1");</code></example>
    public sealed class StrictCode : SingleValueObject<string>
    {
        private StrictCode(string value) : base(value) { }

        /// <summary>Creates a nonblank code or reports invalid input.</summary>
        /// <example><code>var code = StrictCode.Create("SKU-1");</code></example>
        public static StrictCode Create(string value) => string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Supply a code.", nameof(value))
            : new StrictCode(value);
    }

    /// <summary>Uses a public constructor for types that have no static factory.</summary>
    /// <param name="value">The scalar to store.</param>
    /// <example><code>var quantity = new ConstructorQuantity(2);</code></example>
    public sealed class ConstructorQuantity(int value) : SingleValueObject<int>(value);

    /// <summary>Exercises the inherited JSON factory contract with different scalar types.</summary>
    /// <typeparam name="T">The stored scalar type.</typeparam>
    /// <example><code>var value = ScalarValue&lt;Guid&gt;.Create(Guid.NewGuid());</code></example>
    public sealed class ScalarValue<T> : SingleValueObject<T>
    {
        private ScalarValue(T value) : base(value) { }

        /// <summary>Wraps a scalar without further validation.</summary>
        /// <example><code>var value = ScalarValue&lt;int?&gt;.Create(null);</code></example>
        public static Result<ScalarValue<T>> Create(T value) => Result<ScalarValue<T>>.Success(new ScalarValue<T>(value));
    }
}
