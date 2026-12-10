// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Persistence;

using System.Text.Json;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain.Model;
using Fictional.Catalog;
using Fictional.Inventory;
using Fictional.Purchasing;

/// <summary>Reconstructs immutable values through their validating factories.</summary>
/// <example><code>var quantity = PurchasingValueConversions.ReadQuantity(2);</code></example>
public static class PurchasingValueConversions
{
    private static readonly JsonSerializerOptions JsonOptions = DefaultJsonSerializerOptions.Create();

    /// <summary>Reads a positive ordered quantity.</summary>
    /// <example><code>var quantity = PurchasingValueConversions.ReadQuantity(2);</code></example>
    public static OrderedQuantity ReadQuantity(int value) => Require(OrderedQuantity.Create(value));

    /// <summary>Reads a nonnegative stock count.</summary>
    /// <example><code>var count = PurchasingValueConversions.ReadStock(0);</code></example>
    public static StockOnHand ReadStock(int value) => Require(StockOnHand.Create(value));

    /// <summary>Reads a canonical stock-keeping code.</summary>
    /// <example><code>var sku = PurchasingValueConversions.ReadSku("sku-1024");</code></example>
    public static Sku ReadSku(string value) => Require(Sku.Create(value));

    /// <summary>Reads a trimmed nonblank supplier name.</summary>
    /// <example><code>var name = PurchasingValueConversions.ReadName(" Harbor Supplies ");</code></example>
    public static NonBlankString ReadName(string value) => Require(NonBlankString.Create(value));

    /// <summary>Reads a mailbox under the supplier directory's policy.</summary>
    /// <example><code>var email = PurchasingValueConversions.ReadEmail("Buyer@Supplier.Example");</code></example>
    public static SupplierEmailAddress ReadEmail(string value) => Require(SupplierEmailAddress.Create(value));

    /// <summary>Rejects unit prices that cannot round-trip through decimal(28,12) without rounding or overflow.</summary>
    /// <example><code>var price = PurchasingValueConversions.UnitPrice(12.123456789012m);</code></example>
    public static decimal UnitPrice(decimal value) => value >= 0m && value < 10000000000000000m && decimal.Round(value, 12) == value
        ? value : throw new InvalidOperationException("Unit prices must fit decimal(28,12) without rounding.");

    /// <summary>Writes a complete immutable value without losing decimal or date precision.</summary>
    /// <example><code>var json = PurchasingValueConversions.WriteJson(offer);</code></example>
    public static string WriteJson<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    /// <summary>Reads a complete value using the declared JSON factory contracts.</summary>
    /// <example><code>var offer = PurchasingValueConversions.ReadJson&lt;SupplierOffer&gt;(json);</code></example>
    public static T ReadJson<T>(string value) => JsonSerializer.Deserialize<T>(value, JsonOptions)
        ?? throw new InvalidOperationException($"A stored {typeof(T).Name} cannot be null.");

    private static T Require<T>(Result<T> result) => result.IsSuccess ? result.Value
        : throw new InvalidOperationException($"Invalid stored {typeof(T).Name}: {string.Join(" ", result.Messages)}");
}
