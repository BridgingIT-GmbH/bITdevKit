// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Inventory;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain.Model;

/// <summary>Represents the number of units currently in stock, including zero.</summary>
/// <example><code>var stock = StockOnHand.Create(0);</code></example>
public sealed class StockOnHand : ComparableSingleValueObject<int>
{
    private StockOnHand(int value) : base(value) { }

    /// <summary>Creates a stock level if the number of units is nonnegative.</summary>
    /// <example><code>var stock = StockOnHand.Create(8);</code></example>
    public static Result<StockOnHand> Create(int value) => value >= 0
        ? Result<StockOnHand>.Success(new StockOnHand(value))
        : Result<StockOnHand>.Failure("Stock on hand must be nonnegative.");
}
