// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

using Fictional.Catalog;
using Fictional.Inventory;

/// <summary>Verifies the stock aggregate's catalog reference and count rules.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StockTests</code></example>
public class StockTests
{
    /// <summary>Checks that both the stock record and catalog item need assigned IDs.</summary>
    /// <example><code>Stock.Register(stockId, itemId);</code></example>
    [Fact]
    public void Register_MissingIdentity_ReturnsFailure()
    {
        var stockId = StockId.Create(Guid.NewGuid());
        var itemId = CatalogItemId.Create("CAT-1024");

        Stock.Register(null, itemId).IsFailure.ShouldBeTrue();
        Stock.Register(StockId.Create(Guid.Empty), itemId).IsFailure.ShouldBeTrue();
        Stock.Register(stockId, null).IsFailure.ShouldBeTrue();
        Stock.Register(stockId, CatalogItemId.Create(" ")).IsFailure.ShouldBeTrue();
    }

    /// <summary>Checks that a stock record accepts valid counts for its referenced catalog item.</summary>
    /// <example><code>stock.RecordCount(3);</code></example>
    [Fact]
    public void RecordCount_NegativeCount_PreservesLastCount()
    {
        var itemId = CatalogItemId.Create("CAT-1024");
        var stockId = StockId.Create(Guid.NewGuid());
        var sut = Stock.Register(stockId, itemId).Value;
        sut.OnHand.Value.ShouldBe(0);
        sut.RecordCount(3).IsSuccess.ShouldBeTrue();

        sut.RecordCount(-1).IsFailure.ShouldBeTrue();
        sut.OnHand.Value.ShouldBe(3);
        sut.CatalogItemId.ShouldBe(itemId);
        sut.Id.ShouldBe(stockId);
        sut.RecordCount(0).IsSuccess.ShouldBeTrue();
        sut.OnHand.Value.ShouldBe(0);
    }
}
