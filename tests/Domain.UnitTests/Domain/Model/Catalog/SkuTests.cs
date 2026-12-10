// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

using System.Text.Json;
using BridgingIT.DevKit.Domain.Model;
using Fictional.Catalog;
using Fictional.Inventory;
using Fictional.Purchasing;

/// <summary>Verifies SKU normalization, validation, serialization, and independence from aggregate identity.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SkuTests</code></example>
public class SkuTests
{
    /// <summary>Produces a canonical code with equality and hashing independent of input case and surrounding whitespace.</summary>
    /// <example><code>Sku.Create(" sku-1024 ").Value.Value.ShouldBe("SKU-1024");</code></example>
    [Theory]
    [InlineData(" sku-1024 ", "SKU-1024")]
    [InlineData("tape-clear-50", "TAPE-CLEAR-50")]
    [InlineData("a", "A")]
    [InlineData("0012", "0012")]
    public void Create_ValidCode_NormalizesIdentity(string input, string expected)
    {
        var sut = Sku.Create(input).Value;

        sut.Value.ShouldBe(expected);
        sut.ToString().ShouldBe(expected);
        sut.ShouldBe(Sku.Create(expected).Value);
        sut.GetHashCode().ShouldBe(Sku.Create(expected).Value.GetHashCode());
        sut.ShouldNotBe(Sku.Create(expected + "A").Value);
    }

    /// <summary>Rejects missing codes, unsupported characters, and empty code segments.</summary>
    /// <example><code>Sku.Create("TAPE--50").IsFailure</code></example>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("-TAPE")]
    [InlineData("TAPE-")]
    [InlineData("TAPE--50")]
    [InlineData("TAPE 50")]
    [InlineData("TAPE_50")]
    [InlineData("TAPE/50")]
    [InlineData("TÄPE")]
    public void Create_InvalidCode_ReturnsFailure(string input)
    {
        Sku.Create(input).IsFailure.ShouldBeTrue();
    }

    /// <summary>Enforces the catalog's maximum code length after trimming.</summary>
    /// <example><code>Sku.Create(new string('A', 33)).IsFailure</code></example>
    [Fact]
    public void Create_LengthBoundary_Accepts32Characters()
    {
        Sku.Create(" " + new string('A', 32) + " ").IsSuccess.ShouldBeTrue();
        Sku.Create(new string('A', 33)).IsFailure.ShouldBeTrue();
    }

    /// <summary>Restores scalar values and dictionary keys through the same validating factory.</summary>
    /// <example><code>var sku = JsonSerializer.Deserialize&lt;Sku&gt;(json, options);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RoundTrip_JsonValuesAndKeys_PreservesCanonicalCodes(bool useDefaults)
    {
        var options = useDefaults ? DefaultJsonSerializerOptions.Create()
            : new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new FactoryJsonConverterFactory() } };
        var sut = Sku.Create(" sku-1024 ").Value;

        var json = JsonSerializer.SerializeToElement(sut, options);
        var restored = json.Deserialize<Sku>(options);
        var lookup = new Dictionary<Sku, string> { [sut] = "Packing tape" };
        var keys = JsonSerializer.SerializeToElement(lookup, options);

        json.GetProperty("value").GetString().ShouldBe("SKU-1024");
        restored.ShouldBe(sut);
        restored.GetHashCode().ShouldBe(sut.GetHashCode());
        JsonSerializer.Deserialize<Sku>("{\"value\":\" tape-clear-50 \"}", options).Value.ShouldBe("TAPE-CLEAR-50");
        keys.GetProperty("SKU-1024").GetString().ShouldBe("Packing tape");
        keys.Deserialize<Dictionary<Sku, string>>(options)[sut].ShouldBe("Packing tape");
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<Sku>("{\"value\":\"TAPE--50\"}", options));
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<Dictionary<Sku, string>>("{\"TAPE--50\":\"Tape\"}", options));
    }

    /// <summary>Keeps order and inventory references stable when a catalog code changes.</summary>
    /// <example><code>item.ChangeSku(Sku.Create("TAPE-CLEAR-50").Value);</code></example>
    [Fact]
    public void ChangeSku_NewCode_PreservesAggregateReferencesAndRejectsMissingCode()
    {
        var itemId = CatalogItemId.Create("CAT-1024");
        var sut = CatalogItem.Register(itemId, Sku.Create("SKU-1024").Value, "Packing tape").Value;
        var order = PurchaseOrder.CreateDraft(PurchaseOrderId.Create(Guid.NewGuid()), SupplierId.Create("SUP-2048")).Value;
        order.ReplaceLines([new(PurchaseOrderLineId.Create(Guid.NewGuid()), sut.Id, 2, 12.50m)]).IsSuccess.ShouldBeTrue();
        var stock = Stock.Register(StockId.Create(Guid.NewGuid()), sut.Id).Value;

        sut.ChangeSku(Sku.Create("tape-clear-50").Value).IsSuccess.ShouldBeTrue();

        sut.Sku.Value.ShouldBe("TAPE-CLEAR-50");
        sut.Id.ShouldBe(itemId);
        order.Lines[0].CatalogItemId.ShouldBe(sut.Id);
        stock.CatalogItemId.ShouldBe(sut.Id);
        var change = sut.DomainEvents.GetAll().OfType<CatalogItemSkuChanged>().ShouldHaveSingleItem();
        change.CatalogItemId.ShouldBe(itemId);
        change.Sku.ShouldBe(sut.Sku);
        sut.ChangeSku(null).IsFailure.ShouldBeTrue();
        sut.ChangeSku(Sku.Create(" TAPE-CLEAR-50 ").Value).IsSuccess.ShouldBeTrue();
        sut.DomainEvents.GetAll().ShouldHaveSingleItem().ShouldBeSameAs(change);
        CatalogItem.Register(itemId, null, "Packing tape").IsFailure.ShouldBeTrue();
    }
}
