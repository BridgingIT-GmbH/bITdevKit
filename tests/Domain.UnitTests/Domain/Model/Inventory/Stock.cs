// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Inventory;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain.Model;
using Fictional.Catalog;

/// <summary>Owns the counted stock for a catalog item.</summary>
/// <example><code>var openingStock = Stock.Register(StockId.Create(Guid.NewGuid()), catalogItem.Id);</code></example>
[TypedEntityId<Guid>]
public sealed partial class Stock : AuditableAggregateRoot<StockId>, IConcurrency
{
    private Stock() { }

    private Stock(StockId id, CatalogItemId catalogItemId)
    {
        this.Id = id;
        this.CatalogItemId = catalogItemId;
    }

    /// <summary>Identifies the separate catalog item aggregate.</summary>
    /// <example><code>var itemId = stock.CatalogItemId.Value;</code></example>
    public CatalogItemId CatalogItemId { get; private set; }

    /// <summary>Gets the most recently recorded number of units on hand.</summary>
    /// <example><code>var units = stock.OnHand.Value;</code></example>
    public StockOnHand OnHand { get; private set; } = StockOnHand.Create(0).Value;

    /// <summary>Gets or sets the persistence token protecting stock counts from concurrent replacement.</summary>
    /// <example><code>var expectedVersion = stock.ConcurrencyVersion;</code></example>
    public Guid ConcurrencyVersion { get; set; }

    /// <summary>Registers a stock record at zero units for an assigned catalog item.</summary>
    /// <example><code>var result = Stock.Register(stockId, catalogItem.Id);</code></example>
    public static Result<Stock> Register(StockId id, CatalogItemId catalogItemId) =>
        id is null || id.IsEmpty || string.IsNullOrWhiteSpace(catalogItemId?.Value)
            ? Result<Stock>.Failure("Assign a stock ID and a catalog item.")
            : Result<Stock>.Success(new Stock(id, catalogItemId));

    /// <summary>Records a physical count that is zero or greater.</summary>
    /// <example><code>var result = stock.RecordCount(3);</code></example>
    public Result RecordCount(int units)
    {
        var count = StockOnHand.Create(units);
        if (count.IsFailure)
        {
            return count;
        }

        this.OnHand = count.Value;
        return Result.Success();
    }
}
