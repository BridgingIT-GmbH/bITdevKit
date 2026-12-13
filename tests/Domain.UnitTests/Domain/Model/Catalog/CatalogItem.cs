// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Catalog;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;

/// <summary>Owns the identity and current name of a catalog product.</summary>
/// <example><code>var item = CatalogItem.Register(CatalogItemId.Create("CAT-1024"), Sku.Create("SKU-1024").Value, "Packing tape");</code></example>
public sealed class CatalogItem : AuditableAggregateRoot<CatalogItemId>, IConcurrency
{
    private CatalogItem() { }

    private CatalogItem(CatalogItemId id, Sku sku, string name)
    {
        this.Id = id;
        this.Sku = sku;
        this.Name = name;
    }

    /// <summary>Gets the current stock-keeping code independently of the aggregate's identity.</summary>
    /// <example><code>var code = item.Sku.Value;</code></example>
    public Sku Sku { get; private set; }

    /// <summary>Gets the current name in the catalog.</summary>
    /// <example><code>var name = item.Name;</code></example>
    public string Name { get; private set; }

    /// <summary>Gets or sets the persistence token protecting catalog edits and audit deletion.</summary>
    /// <example><code>var expectedVersion = item.ConcurrencyVersion;</code></example>
    public Guid ConcurrencyVersion { get; set; }

    /// <summary>Creates a catalog item with an assigned identity, validated SKU, and nonblank display name.</summary>
    /// <example><code>var item = CatalogItem.Register(itemId, Sku.Create("SKU-1024").Value, "Packing tape");</code></example>
    public static Result<CatalogItem> Register(CatalogItemId id, Sku sku, string name) =>
        string.IsNullOrWhiteSpace(id?.Value) || sku is null || string.IsNullOrWhiteSpace(name)
            ? Result<CatalogItem>.Failure("Assign a catalog item ID, SKU, and name.")
            : Result<CatalogItem>.Success(new CatalogItem(id, sku, name.Trim()));

    /// <summary>Changes the stock-keeping code while retaining the identity used by orders and stock records.</summary>
    /// <example><code>var changed = item.ChangeSku(Sku.Create("TAPE-CLEAR-50").Value);</code></example>
    public Result<CatalogItem> ChangeSku(Sku sku) => sku is null
        ? Result<CatalogItem>.Failure("Supply a validated SKU.")
        : this.Change().Set(item => item.Sku, sku)
            .Register(item => new CatalogItemSkuChanged(item.Id, sku)).Apply();

    /// <summary>Changes the catalog name while retaining the item's identity.</summary>
    /// <example><code>var renamed = item.Rename("Clear packing tape");</code></example>
    public Result Rename(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Result.Failure("Supply a catalog item name.");
        }

        this.Name = name.Trim();
        return Result.Success();
    }
}

/// <summary>Records a catalog item's new stock-keeping code under its stable aggregate identity.</summary>
/// <example><code>var changes = item.DomainEvents.GetAll().OfType&lt;CatalogItemSkuChanged&gt;();</code></example>
public sealed class CatalogItemSkuChanged(CatalogItemId catalogItemId, Sku sku) : DomainEventBase
{
    /// <summary>Gets the stable identity of the catalog item.</summary>
    /// <example><code>var id = change.CatalogItemId;</code></example>
    public CatalogItemId CatalogItemId { get; } = catalogItemId;

    /// <summary>Gets the new stock-keeping code.</summary>
    /// <example><code>var code = change.Sku.Value;</code></example>
    public Sku Sku { get; } = sku;
}
