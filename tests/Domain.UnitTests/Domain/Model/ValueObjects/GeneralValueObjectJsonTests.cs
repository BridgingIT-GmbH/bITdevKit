// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;
using BridgingIT.DevKit.Domain.Model;

/// <summary>Checks reconstruction and rejection of invalid JSON for all seven general-purpose value objects.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~GeneralValueObjectJsonTests</code></example>
[UnitTest("Domain")]
public class GeneralValueObjectJsonTests
{
    /// <summary>Checks built-in string-backed keys with DevKit defaults and explicit factory registration.</summary>
    /// <example><code>var cases = StringDictionaryKeys();</code></example>
    public static IEnumerable<object[]> StringDictionaryKeys() =>
        new[]
        {
            new object[] { typeof(CountryCode), " de ", "DE" },
            [typeof(EmailAddress), " Buyer@EXAMPLE.COM ", "Buyer@example.com"],
            [typeof(WebAddress), "HTTPS://EXAMPLE.COM:443/orders#details", "https://example.com/orders#details"],
            [typeof(NonBlankString), " Café \"tape\" \\ boxes ", "Café \"tape\" \\ boxes"],
            [typeof(Currency), "EUR", "EUR"]
        }.SelectMany(row => new[] { row.Concat(new object[] { true }).ToArray(), row.Concat(new object[] { false }).ToArray() });

    /// <summary>Normalizes keys through factories and preserves their scalar identity over repeated JSON roundtrips.</summary>
    /// <example><code>var countries = JsonSerializer.Deserialize&lt;Dictionary&lt;CountryCode, string&gt;&gt;(json, options);</code></example>
    [Theory]
    [MemberData(nameof(StringDictionaryKeys))]
    public void RoundTrip_StringBackedDictionaryKeys_PreservesNormalizedIdentity(Type type, string input, string canonical, bool useDefaults)
    {
        var options = CreateOptions(useDefaults);
        var dictionaryType = typeof(Dictionary<,>).MakeGenericType(type, typeof(string));
        var inputJson = JsonSerializer.Serialize(new Dictionary<string, string> { [input] = "Stored value" });

        var sut = (IDictionary)JsonSerializer.Deserialize(inputJson, dictionaryType, options);
        var json = JsonSerializer.SerializeToElement(sut, dictionaryType, options);
        var restored = (IDictionary)json.Deserialize(dictionaryType, options);

        json.EnumerateObject().ShouldHaveSingleItem().Name.ShouldBe(canonical);
        var key = sut.Keys.Cast<object>().Single();
        var restoredKey = restored.Keys.Cast<object>().Single();
        restoredKey.ShouldBe(key);
        restoredKey.GetHashCode().ShouldBe(key.GetHashCode());
        restored[key].ShouldBe("Stored value");
    }

    /// <summary>Rejects invalid keys through both result-returning and exception-throwing factories.</summary>
    /// <example><code>JsonSerializer.Deserialize&lt;Dictionary&lt;CountryCode, string&gt;&gt;(json, options);</code></example>
    [Theory]
    [InlineData(typeof(CountryCode), "ZZ")]
    [InlineData(typeof(EmailAddress), "not an email")]
    [InlineData(typeof(WebAddress), "/relative")]
    [InlineData(typeof(NonBlankString), " ")]
    [InlineData(typeof(Currency), "eur")]
    [InlineData(typeof(Currency), "INVALID")]
    public void Deserialize_InvalidDictionaryKey_ThrowsJsonException(Type type, string input)
    {
        var options = CreateOptions(true);
        var dictionaryType = typeof(Dictionary<,>).MakeGenericType(type, typeof(string));
        var sut = JsonSerializer.Serialize(new Dictionary<string, string> { [input] = "Stored value" });

        Should.Throw<JsonException>(() => JsonSerializer.Deserialize(sut, dictionaryType, options));
    }

    /// <summary>Validates implicitly supplied currency codes before an exchange rate can contain them.</summary>
    /// <example><code>ExchangeRate.Create("eur", "USD", 1.08m);</code></example>
    [Theory]
    [InlineData("eur", "USD")]
    [InlineData("EUR", "usd")]
    [InlineData("INVALID", "USD")]
    [InlineData("EUR", "INVALID")]
    [InlineData("", "USD")]
    public void ExchangeRate_ImplicitInvalidCurrency_ThrowsArgumentException(string from, string to)
    {
        Should.Throw<ArgumentException>(() => ExchangeRate.Create(from, to, 1.08m));
    }

    /// <summary>Preserves rates and monetary behavior when currencies originate from valid implicit string conversions.</summary>
    /// <example><code>var rate = ExchangeRate.Create("EUR", "USD", 1.08m).Value;</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RoundTrip_ExchangeRateWithImplicitCurrencies_PreservesCurrencyContracts(bool useDefaults)
    {
        var options = CreateOptions(useDefaults);
        var sut = ExchangeRate.Create("EUR", "USD", 1.08m).Value;

        var restored = JsonSerializer.Deserialize<ExchangeRate>(JsonSerializer.Serialize(sut, options), options);

        restored.ShouldBe(sut);
        restored.FromCurrency.Symbol.ShouldBe("€");
        restored.ToCurrency.Symbol.ShouldBe("$");
        restored.Convert(Money.Create(100m, "EUR")).Value.ShouldBe(Money.Create(108m, "USD"));
    }

    /// <summary>Supplies each type with both DevKit defaults and explicitly registered factory options.</summary>
    /// <example><code>var cases = JsonTypes();</code></example>
    public static IEnumerable<object[]> JsonTypes() =>
        new[] { typeof(Percentage), typeof(Temperature), typeof(TimeInterval), typeof(WebAddress), typeof(NonBlankString), typeof(ExchangeRate), typeof(GeoCoordinate), typeof(CountryCode) }
            .SelectMany(type => new[] { new object[] { type, true }, new object[] { type, false } });

    /// <summary>Restores each concrete value and keeps null references distinct from present values.</summary>
    /// <example><code>var restored = JsonSerializer.Deserialize(json, type, options);</code></example>
    [Theory]
    [MemberData(nameof(JsonTypes))]
    public void RoundTrip_ConcreteValues_PreservesTheirContracts(Type type, bool useDefaults)
    {
        var options = CreateOptions(useDefaults);
        var sut = CreateValue(type);

        var json = JsonSerializer.SerializeToElement(sut, type, options);
        var restored = json.Deserialize(type, options);

        restored.ShouldBe(sut);
        restored.GetHashCode().ShouldBe(sut.GetHashCode());
        JsonSerializer.Deserialize("null", type, options).ShouldBeNull();
        if (type == typeof(Percentage) || type == typeof(Temperature) || type == typeof(WebAddress) || type == typeof(NonBlankString))
        {
            json.EnumerateObject().ShouldHaveSingleItem().Name.ShouldBe("value");
        }
        else if (type == typeof(CountryCode))
        {
            json.EnumerateObject().Count().ShouldBe(2);
            json.GetProperty("value").GetString().ShouldBe("DE");
            json.GetProperty("name").GetString().ShouldBe("Germany");
            ((CountryCode)restored).Name.ShouldBe("Germany");
        }
        else if (type == typeof(TimeInterval))
        {
            json.EnumerateObject().Count().ShouldBe(2);
            ((TimeInterval)restored).Start.Offset.ShouldBe(TimeSpan.Zero);
        }
    }

    /// <summary>Rejects missing, malformed, and factory-invalid data, including nested currencies and non-finite coordinates.</summary>
    /// <example><code>JsonSerializer.Deserialize&lt;CountryCode&gt;("{\"value\":\"ZZ\"}", options);</code></example>
    [Theory]
    [InlineData(typeof(Temperature), "{\"value\":-274}")]
    [InlineData(typeof(Percentage), "{}")]
    [InlineData(typeof(Percentage), "{\"value\":null}")]
    [InlineData(typeof(Percentage), "{\"value\":\"bad\"}")]
    [InlineData(typeof(Percentage), "{\"value\":1e100}")]
    [InlineData(typeof(NonBlankString), "{}")]
    [InlineData(typeof(NonBlankString), "{\"value\":null}")]
    [InlineData(typeof(NonBlankString), "{\"value\":\"  \"}")]
    [InlineData(typeof(WebAddress), "{\"value\":\"/relative\"}")]
    [InlineData(typeof(WebAddress), "{\"value\":\"ftp://example.com/\"}")]
    [InlineData(typeof(WebAddress), "{\"value\":\"https://user:password@example.com/\"}")]
    [InlineData(typeof(WebAddress), "{\"value\":null}")]
    [InlineData(typeof(CountryCode), "{\"value\":\"ZZ\"}")]
    [InlineData(typeof(CountryCode), "{\"value\":\"SU\"}")]
    [InlineData(typeof(CountryCode), "{\"value\":null}")]
    [InlineData(typeof(CountryCode), "{}")]
    [InlineData(typeof(CountryCode), "{\"name\":\"Germany\"}")]
    [InlineData(typeof(GeoCoordinate), "{\"latitude\":91,\"longitude\":0}")]
    [InlineData(typeof(GeoCoordinate), "{\"latitude\":0,\"longitude\":181}")]
    [InlineData(typeof(GeoCoordinate), "{\"latitude\":\"NaN\",\"longitude\":0}")]
    [InlineData(typeof(GeoCoordinate), "{\"latitude\":0,\"longitude\":\"Infinity\"}")]
    [InlineData(typeof(GeoCoordinate), "{\"latitude\":0}")]
    [InlineData(typeof(TimeInterval), "{\"start\":\"2026-12-09T10:00:00Z\",\"end\":\"2026-12-09T10:00:00Z\"}")]
    [InlineData(typeof(TimeInterval), "{\"start\":\"2026-12-09T10:00:00Z\",\"end\":\"2026-12-09T09:00:00Z\"}")]
    [InlineData(typeof(TimeInterval), "{\"start\":\"2026-12-09T10:00:00Z\"}")]
    [InlineData(typeof(TimeInterval), "{\"start\":null,\"end\":\"2026-12-09T10:00:00Z\"}")]
    [InlineData(typeof(ExchangeRate), "{\"fromCurrency\":{\"code\":\"EUR\"},\"toCurrency\":{\"code\":\"USD\"},\"rate\":0}")]
    [InlineData(typeof(ExchangeRate), "{\"fromCurrency\":null,\"toCurrency\":{\"code\":\"USD\"},\"rate\":1}")]
    [InlineData(typeof(ExchangeRate), "{\"fromCurrency\":{\"code\":\"XXX\"},\"toCurrency\":{\"code\":\"USD\"},\"rate\":1}")]
    [InlineData(typeof(ExchangeRate), "{\"fromCurrency\":{\"code\":\"EUR\"},\"toCurrency\":{\"code\":\"EUR\"},\"rate\":2}")]
    [InlineData(typeof(ExchangeRate), "{\"fromCurrency\":{\"code\":\"EUR\"},\"toCurrency\":{\"code\":\"USD\"}}")]
    public void Deserialize_InvalidJson_ThrowsJsonException(Type type, string json)
    {
        var sut = DefaultJsonSerializerOptions.Create(options => options.NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals);

        Should.Throw<JsonException>(() => JsonSerializer.Deserialize(json, type, sut));
    }

    /// <summary>Runs normalization on reads instead of accepting arbitrary stored strings.</summary>
    /// <example><code>var country = JsonSerializer.Deserialize&lt;CountryCode&gt;(json, options);</code></example>
    [Fact]
    public void Deserialize_NonCanonicalJson_UsesNormalizingFactories()
    {
        var sut = DefaultJsonSerializerOptions.Create();

        JsonSerializer.Deserialize<CountryCode>("{\"value\":\" de \"}", sut).Value.ShouldBe("DE");
        JsonSerializer.Deserialize<NonBlankString>("{\"value\":\" Packing tape \"}", sut).Value.ShouldBe("Packing tape");
        JsonSerializer.Deserialize<WebAddress>("{\"value\":\"HTTPS://EXAMPLE.COM:443/orders#details\"}", sut)
            .Value.ShouldBe("https://example.com/orders#details");
        var interval = JsonSerializer.Deserialize<TimeInterval>(
            "{\"start\":\"2026-12-09T10:00:00+02:00\",\"end\":\"2026-12-09T11:00:00+02:00\"}", sut);
        interval.Start.Hour.ShouldBe(8);
        interval.Start.Offset.ShouldBe(TimeSpan.Zero);
        JsonSerializer.Deserialize<Percentage>("{\"value\":-15}", sut).Value.ShouldBe(-15m);
    }

    /// <summary>Restores every assigned country and its derived name with either factory registration.</summary>
    /// <example><code>var restored = JsonSerializer.Deserialize&lt;CountryCode&gt;(json, options);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CountryCode_RoundTrip_PreservesAllCodesAndNames(bool useDefaults)
    {
        var options = CreateOptions(useDefaults);
        foreach (var code in CountryCode.SupportedCodes)
        {
            var sut = CountryCode.Create(code).Value;

            var json = JsonSerializer.SerializeToElement(sut, options);
            var restored = json.Deserialize<CountryCode>(options);

            json.GetProperty("value").GetString().ShouldBe(code);
            json.GetProperty("name").GetString().ShouldBe(sut.Name);
            restored.ShouldBe(sut);
            restored.Value.ShouldBe(code);
            restored.Name.ShouldBe(sut.Name);
            restored.GetHashCode().ShouldBe(sut.GetHashCode());
        }
    }

    /// <summary>Accepts older code-only JSON and derives the name instead of trusting stored display text.</summary>
    /// <example><code>var country = JsonSerializer.Deserialize&lt;CountryCode&gt;(json, options);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CountryCode_Deserialize_DerivesNameFromCode(bool useDefaults)
    {
        var options = CreateOptions(useDefaults);
        options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;

        var sut = JsonSerializer.Deserialize<CountryCode>("{\"value\":\" de \"}", options);
        var withStoredName = JsonSerializer.Deserialize<CountryCode>("{\"value\":\"DE\",\"name\":\"Incorrect name\"}", options);

        sut.Value.ShouldBe("DE");
        sut.Name.ShouldBe("Germany");
        withStoredName.ShouldBe(sut);
        withStoredName.Name.ShouldBe("Germany");
    }

    /// <summary>Preserves nested values and null positions through both stream deserialization overloads.</summary>
    /// <example><code>var restored = serializer.Deserialize&lt;PurchasingValues&gt;(stream);</code></example>
    [Fact]
    public void RoundTrip_StreamModel_PreservesNestedValuesAndBehavior()
    {
        ISerializer sut = new SystemTextJsonSerializer();
        var country = CountryCode.Create("de").Value;
        var link = WebAddress.Create("https://supplier.example/Orders#details").Value;
        var model = new PurchasingValues(
            (Percentage)CreateValue(typeof(Percentage)), (TimeInterval)CreateValue(typeof(TimeInterval)), link,
            (NonBlankString)CreateValue(typeof(NonBlankString)), (ExchangeRate)CreateValue(typeof(ExchangeRate)),
            (GeoCoordinate)CreateValue(typeof(GeoCoordinate)), country, [null, country],
            new Dictionary<string, WebAddress> { ["catalog"] = link, ["optional"] = null });
        using var stream = new MemoryStream();

        sut.Serialize(model, stream);
        var generic = sut.Deserialize<PurchasingValues>(stream);
        var runtime = (PurchasingValues)sut.Deserialize(stream, typeof(PurchasingValues));

        foreach (var restored in new[] { generic, runtime })
        {
            restored.Discount.ShouldBe(model.Discount);
            restored.Discount.Of(200m).ShouldBe(30m);
            restored.Delivery.ShouldBe(model.Delivery);
            restored.Delivery.Duration.ShouldBe(TimeSpan.FromHours(2));
            restored.CatalogLink.ShouldBe(link);
            restored.Description.ShouldBe(model.Description);
            restored.Rate.ShouldBe(model.Rate);
            restored.Rate.Convert(Money.Create(100m, Currency.Euro)).Value.Amount.ShouldBe(108m);
            restored.Warehouse.ShouldBe(model.Warehouse);
            restored.Destination.ShouldBe(country);
            restored.Destination.Name.ShouldBe("Germany");
            restored.Countries.ShouldBe(model.Countries);
            restored.Links["catalog"].ShouldBe(link);
            restored.Links["optional"].ShouldBeNull();
        }
    }

    /// <summary>Supports strict member handling and explicit naming policies for the new factory contracts.</summary>
    /// <example><code>var options = DefaultJsonSerializerOptions.Create();</code></example>
    [Fact]
    public void RoundTrip_StrictOptions_PreservesDeclaredMembers()
    {
        var sut = DefaultJsonSerializerOptions.Create(options =>
        {
            options.PropertyNamingPolicy = null;
            options.PropertyNameCaseInsensitive = false;
            options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        });
        foreach (var type in new[] { typeof(Percentage), typeof(Temperature), typeof(TimeInterval), typeof(WebAddress), typeof(NonBlankString), typeof(ExchangeRate), typeof(GeoCoordinate), typeof(CountryCode) })
        {
            var value = CreateValue(type);
            JsonSerializer.Deserialize(JsonSerializer.Serialize(value, type, sut), type, sut).ShouldBe(value);
        }

        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<CountryCode>("{\"Value\":\"DE\",\"extra\":true}", sut));
    }

    private static JsonSerializerOptions CreateOptions(bool useDefaults) => useDefaults
        ? DefaultJsonSerializerOptions.Create()
        : new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new FactoryJsonConverterFactory() } };

    private static object CreateValue(Type type)
    {
        var start = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.FromHours(2));
        return type.Name switch
        {
            nameof(Temperature) => Temperature.FromCelsius(-12.3456789012345).Value,
            nameof(Percentage) => Percentage.Create(15m).Value,
            nameof(TimeInterval) => TimeInterval.Create(start, start.AddHours(2)).Value,
            nameof(WebAddress) => WebAddress.Create("https://supplier.example/Orders#details").Value,
            nameof(NonBlankString) => NonBlankString.Create(" Packing tape ").Value,
            nameof(ExchangeRate) => ExchangeRate.Create(Currency.Euro, Currency.UsDollar, 1.08m).Value,
            nameof(GeoCoordinate) => GeoCoordinate.Create(52.52, 13.405).Value,
            nameof(CountryCode) => CountryCode.Create("de").Value,
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
    }

    /// <summary>Combines the new values in a purchasing payload with nullable collection entries.</summary>
    /// <example><code>var restored = serializer.Deserialize&lt;PurchasingValues&gt;(stream);</code></example>
    public sealed record PurchasingValues(
        Percentage Discount, TimeInterval Delivery, WebAddress CatalogLink, NonBlankString Description,
        ExchangeRate Rate, GeoCoordinate Warehouse, CountryCode Destination,
        IReadOnlyList<CountryCode> Countries, Dictionary<string, WebAddress> Links);
}
