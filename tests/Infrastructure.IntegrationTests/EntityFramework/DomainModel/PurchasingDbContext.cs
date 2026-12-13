// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Persistence;

using Fictional.Catalog;
using Fictional.Inventory;
using Fictional.Purchasing;
using Microsoft.EntityFrameworkCore;

/// <summary>Maps the purchasing, supplier, catalog, and inventory aggregate boundaries.</summary>
/// <example><code>var context = new PurchasingDbContext(options);</code></example>
public sealed class PurchasingDbContext(DbContextOptions<PurchasingDbContext> options) : DbContext(options)
{
    /// <summary>Gets the orders and their owned lines.</summary>
    /// <example><code>var orders = context.PurchaseOrders;</code></example>
    public DbSet<PurchaseOrder> PurchaseOrders => this.Set<PurchaseOrder>();

    /// <summary>Gets the separately persisted suppliers.</summary>
    /// <example><code>var suppliers = context.Suppliers;</code></example>
    public DbSet<Supplier> Suppliers => this.Set<Supplier>();

    /// <summary>Gets the catalog items with unique canonical SKUs.</summary>
    /// <example><code>var items = context.CatalogItems;</code></example>
    public DbSet<CatalogItem> CatalogItems => this.Set<CatalogItem>();

    /// <summary>Gets stock records referencing catalog items.</summary>
    /// <example><code>var stock = context.Stocks;</code></example>
    public DbSet<Stock> Stocks => this.Set<Stock>();

    /// <summary>Applies only this model's explicit configurations.</summary>
    /// <example><code>await context.Database.EnsureCreatedAsync();</code></example>
    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.ApplyConfiguration(new PurchaseOrderConfiguration());
        builder.ApplyConfiguration(new SupplierConfiguration());
        builder.ApplyConfiguration(new CatalogItemConfiguration());
        builder.ApplyConfiguration(new StockConfiguration());
    }
}
