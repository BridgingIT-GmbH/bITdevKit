// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Serialization;

using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Checks explicit JSON factory contracts independently of domain inheritance.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~FactoryJsonConverterTests</code></example>
[UnitTest("Common")]
public class FactoryJsonConverterTests
{
    /// <summary>Writes canonical scalar dictionary keys regardless of member aliases or dictionary naming policies.</summary>
    /// <example><code>var lookup = new Dictionary&lt;ProductCode, string&gt; { [code] = "Packing tape" };</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RoundTrip_StringFactoryDictionaryKeys_PreservesCanonicalScalar(bool useDefaults)
    {
        var options = useDefaults
            ? DefaultJsonSerializerOptions.Create()
            : new JsonSerializerOptions { Converters = { new FactoryJsonConverterFactory() } };
        options.DictionaryKeyPolicy = JsonNamingPolicy.CamelCase;
        var code = ProductCode.From(" sku-1024 ").Value;
        var sut = new Dictionary<ProductCode, string> { [code] = "Packing tape" };

        var json = JsonSerializer.SerializeToElement(sut, options);
        var restored = json.Deserialize<Dictionary<ProductCode, string>>(options);

        json.EnumerateObject().ShouldHaveSingleItem().Name.ShouldBe("SKU-1024");
        restored.Single().Key.Value.ShouldBe("SKU-1024");
        restored.Single().Value.ShouldBe("Packing tape");
        JsonSerializer.Deserialize<Dictionary<ProductCode, string>>("{\" sku-2048 \":\"Boxes\"}", options)
            .Single().Key.Value.ShouldBe("SKU-2048");
    }

    /// <summary>Reports validating factory failures when JSON property names are used as dictionary keys.</summary>
    /// <example><code>JsonSerializer.Deserialize&lt;Dictionary&lt;ProductCode, string&gt;&gt;(json, options);</code></example>
    [Theory]
    [InlineData("{\"\":\"Packing tape\"}")]
    [InlineData("{\" \":\"Packing tape\"}")]
    public void Deserialize_InvalidStringDictionaryKey_ThrowsJsonException(string json)
    {
        var sut = DefaultJsonSerializerOptions.Create();

        var exception = Should.Throw<JsonException>(() => JsonSerializer.Deserialize<Dictionary<ProductCode, string>>(json, sut));

        exception.Message.ShouldContain("Supply a product code.");
    }

    /// <summary>Leaves non-string factory contracts unsupported as dictionary keys.</summary>
    /// <example><code>JsonSerializer.Serialize(new Dictionary&lt;QuotedAmount, string&gt;(), options);</code></example>
    [Fact]
    public void RoundTrip_NumericFactoryDictionaryKey_ThrowsNotSupportedException()
    {
        var options = DefaultJsonSerializerOptions.Create();
        var sut = new Dictionary<QuotedAmount, string> { [QuotedAmount.Create(12.50m)] = "Price" };

        Should.Throw<NotSupportedException>(() => JsonSerializer.Serialize(sut, options));
        Should.Throw<NotSupportedException>(() => JsonSerializer.Deserialize<Dictionary<QuotedAmount, string>>("{\"12.50\":\"Price\"}", options));
    }

    /// <summary>Uses a custom factory name and a JSON property alias while preserving normalization.</summary>
    /// <example><code>var code = JsonSerializer.Deserialize&lt;ProductCode&gt;(json, options);</code></example>
    [Fact]
    public void RoundTrip_AliasedMember_UsesItsFactoryContract()
    {
        var sut = DefaultJsonSerializerOptions.Create();
        var code = ProductCode.From(" sku-1024 ").Value;

        var json = JsonSerializer.Serialize(code, sut);
        var restored = JsonSerializer.Deserialize<ProductCode>(json, sut);

        JsonSerializer.SerializeToElement(code, sut).GetProperty("sku").GetString().ShouldBe("SKU-1024");
        restored.Value.ShouldBe("SKU-1024");
        JsonSerializer.Deserialize<ProductCode>("{\"SKU\":\" sku-2048 \"}", sut).Value.ShouldBe("SKU-2048");
    }

    /// <summary>Reports factory failures and requires the aliased JSON property.</summary>
    /// <example><code>JsonSerializer.Deserialize&lt;ProductCode&gt;("{\"sku\":null}", options);</code></example>
    [Theory]
    [InlineData("{\"sku\":null}", "Supply a product code.")]
    [InlineData("{\"sku\":\" \"}", "Supply a product code.")]
    [InlineData("{\"value\":\"SKU-1024\"}", "Missing member 'sku'")]
    public void Deserialize_InvalidFactoryInput_ThrowsJsonException(string json, string message)
    {
        var sut = DefaultJsonSerializerOptions.Create();

        var exception = Should.Throw<JsonException>(() => JsonSerializer.Deserialize<ProductCode>(json, sut));

        exception.Message.ShouldContain(message);
    }

    /// <summary>Restores factory values nested in records, arrays, and dictionary values through both stream overloads.</summary>
    /// <example><code>var restored = serializer.Deserialize&lt;CodeEnvelope&gt;(stream);</code></example>
    [Fact]
    public void RoundTrip_StreamOverloads_PreserveNestedFactoryValues()
    {
        ISerializer sut = new SystemTextJsonSerializer();
        var code = ProductCode.From("sku-1024").Value;
        var model = new CodeEnvelope(code, [code, null], new Dictionary<string, ProductCode> { ["primary"] = code });
        using var stream = new MemoryStream();

        sut.Serialize(model, stream);
        var generic = sut.Deserialize<CodeEnvelope>(stream);
        var runtime = (CodeEnvelope)sut.Deserialize(stream, typeof(CodeEnvelope));

        foreach (var restored in new[] { generic, runtime })
        {
            restored.Primary.Value.ShouldBe(code.Value);
            restored.Alternatives.Count.ShouldBe(2);
            restored.Alternatives[0].Value.ShouldBe(code.Value);
            restored.Alternatives[1].ShouldBeNull();
            restored.Lookup["primary"].Value.ShouldBe(code.Value);
        }
    }

    /// <summary>Allows a concrete type's converter attribute to retain its explicitly selected wire format.</summary>
    /// <example><code>JsonSerializer.Serialize(ExplicitCode.Create("SKU-1024"), options);</code></example>
    [Fact]
    public void RoundTrip_TypeConverter_PreservesItsExplicitFormat()
    {
        var sut = DefaultJsonSerializerOptions.Create();
        var value = ExplicitCode.Create("SKU-1024");

        var json = JsonSerializer.Serialize(value, sut);
        var restored = JsonSerializer.Deserialize<ExplicitCode>(json, sut);

        json.ShouldBe("\"SKU-1024\"");
        restored.Value.ShouldBe(value.Value);
    }

    /// <summary>Keeps computed metadata and ignored properties consistent with ordinary object serialization.</summary>
    /// <example><code>var options = DefaultJsonSerializerOptions.Create(options => options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow);</code></example>
    [Fact]
    public void RoundTrip_ComputedMetadata_PreservesShapeWithStrictMemberHandling()
    {
        var sut = DefaultJsonSerializerOptions.Create(options => options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow);
        var code = ProductCode.From("SKU-1024").Value;

        var json = JsonSerializer.SerializeToElement(code, sut);
        var restored = json.Deserialize<ProductCode>(sut);

        json.GetProperty("label").GetString().ShouldBe(code.Label);
        json.TryGetProperty("internalNote", out _).ShouldBeFalse();
        restored.Value.ShouldBe(code.Value);
        restored.Label.ShouldBe(code.Label);
        JsonSerializer.Deserialize<ProductCode>("{\"sku\":\"SKU-1024\",\"label\":\"Altered\"}", sut).Label.ShouldBe(code.Label);
    }

    /// <summary>Uses member-specific number handling in both directions.</summary>
    /// <example><code>var amount = JsonSerializer.Deserialize&lt;QuotedAmount&gt;(json, options);</code></example>
    [Fact]
    public void RoundTrip_MemberNumberHandling_PreservesQuotedDecimalValues()
    {
        var sut = DefaultJsonSerializerOptions.Create();
        var amount = QuotedAmount.Create(12.50m);

        var json = JsonSerializer.SerializeToElement(amount, sut);
        var restored = json.Deserialize<QuotedAmount>(sut);

        json.GetProperty("amount").ValueKind.ShouldBe(JsonValueKind.String);
        restored.Amount.ShouldBe(amount.Amount);
    }

    /// <summary>Uses a property converter even when it is absent from the serializer's global options.</summary>
    /// <example><code>var day = JsonSerializer.Deserialize&lt;ScheduledDay&gt;(json, options);</code></example>
    [Fact]
    public void RoundTrip_MemberConverter_PreservesItsExplicitFormat()
    {
        var sut = new JsonSerializerOptions { Converters = { new FactoryJsonConverterFactory() } };
        var day = ScheduledDay.Create(DayOfWeek.Monday);

        var json = JsonSerializer.SerializeToElement(day, sut);
        var restored = json.Deserialize<ScheduledDay>(sut);

        json.GetProperty("Day").GetString().ShouldBe("Monday");
        restored.Day.ShouldBe(day.Day);
    }

    /// <summary>Combines factory-backed values in an immutable payload.</summary>
    /// <example><code>var envelope = new CodeEnvelope(code, [code], new Dictionary&lt;string, ProductCode&gt;());</code></example>
    public sealed record CodeEnvelope(ProductCode Primary, IReadOnlyList<ProductCode> Alternatives, Dictionary<string, ProductCode> Lookup);

    /// <summary>Uses an explicitly named factory and an aliased member.</summary>
    /// <example><code>var code = ProductCode.From("sku-1024");</code></example>
    [JsonFactory(nameof(Value), MethodName = nameof(From))]
    public sealed class ProductCode
    {
        private ProductCode(string value) => this.Value = value;

        /// <summary>Gets the normalized product code under its JSON alias.</summary>
        /// <example><code>var code = item.Value;</code></example>
        [JsonPropertyName("sku")]
        public string Value { get; }

        /// <summary>Gets computed metadata that remains part of the object wire format.</summary>
        /// <example><code>var label = code.Label;</code></example>
        public string Label => $"Product {this.Value}";

        /// <summary>Gets an implementation note excluded from the JSON contract.</summary>
        /// <example><code>var note = code.InternalNote;</code></example>
        [JsonIgnore]
        public string InternalNote => "Not serialized";

        /// <summary>Creates a nonblank uppercase product code.</summary>
        /// <example><code>var code = ProductCode.From(" sku-1024 ");</code></example>
        public static Result<ProductCode> From(string value) => string.IsNullOrWhiteSpace(value)
            ? Result<ProductCode>.Failure("Supply a product code.")
            : Result<ProductCode>.Success(new ProductCode(value.Trim().ToUpperInvariant()));
    }

    /// <summary>Selects a string wire format instead of the inherited factory convention.</summary>
    /// <example><code>var code = ExplicitCode.Create("SKU-1024");</code></example>
    [JsonFactory(nameof(Value))]
    [JsonConverter(typeof(ExplicitCodeConverter))]
    public sealed class ExplicitCode
    {
        private ExplicitCode(string value) => this.Value = value;

        /// <summary>Gets the product code.</summary>
        /// <example><code>var code = item.Value;</code></example>
        public string Value { get; }

        /// <summary>Creates a product code with its explicit string converter.</summary>
        /// <example><code>var code = ExplicitCode.Create("SKU-1024");</code></example>
        public static ExplicitCode Create(string value) => new(value);
    }

    /// <summary>Supplies the explicitly selected string wire format.</summary>
    /// <example><code>options.Converters.Add(new ExplicitCodeConverter());</code></example>
    public sealed class ExplicitCodeConverter : JsonConverter<ExplicitCode>
    {
        /// <summary>Reads the product code from a JSON string.</summary>
        /// <example><code>var code = JsonSerializer.Deserialize&lt;ExplicitCode&gt;(json, options);</code></example>
        public override ExplicitCode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            ExplicitCode.Create(reader.GetString());

        /// <summary>Writes the product code as a JSON string.</summary>
        /// <example><code>var json = JsonSerializer.Serialize(code, options);</code></example>
        public override void Write(Utf8JsonWriter writer, ExplicitCode value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Value);
    }

    /// <summary>Specifies the numeric wire format on a factory member.</summary>
    /// <example><code>var amount = QuotedAmount.Create(12.50m);</code></example>
    [JsonFactory(nameof(Amount))]
    public sealed class QuotedAmount
    {
        private QuotedAmount(decimal amount) => this.Amount = amount;

        /// <summary>Gets the amount encoded as a JSON string.</summary>
        /// <example><code>var amount = price.Amount;</code></example>
        [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
        public decimal Amount { get; }

        /// <summary>Creates an amount without further normalization.</summary>
        /// <example><code>var amount = QuotedAmount.Create(12.50m);</code></example>
        public static QuotedAmount Create(decimal amount) => new(amount);
    }

    /// <summary>Uses an enum converter on a single factory member.</summary>
    /// <example><code>var day = ScheduledDay.Create(DayOfWeek.Monday);</code></example>
    [JsonFactory(nameof(Day))]
    public sealed class ScheduledDay
    {
        private ScheduledDay(DayOfWeek day) => this.Day = day;

        /// <summary>Gets the day serialized by its name.</summary>
        /// <example><code>var day = scheduled.Day;</code></example>
        [JsonConverter(typeof(JsonStringEnumConverter<DayOfWeek>))]
        public DayOfWeek Day { get; }

        /// <summary>Creates a scheduled weekday.</summary>
        /// <example><code>var day = ScheduledDay.Create(DayOfWeek.Monday);</code></example>
        public static ScheduledDay Create(DayOfWeek day) => new(day);
    }
}
