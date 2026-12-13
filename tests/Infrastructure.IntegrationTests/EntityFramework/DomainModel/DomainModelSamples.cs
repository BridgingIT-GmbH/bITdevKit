// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.DomainModel;

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using BridgingIT.DevKit.Domain.Model;
using Fictional.Catalog;
using Fictional.Purchasing;

/// <summary>Supplies immutable sample values and verifies complete database rehydration.</summary>
/// <example><code>var delivery = DomainModelSamples.Delivery();</code></example>
public static class DomainModelSamples
{
    /// <summary>Creates delivery values with normalized country, contact, coordinates, and UTC interval.</summary>
    /// <example><code>var delivery = DomainModelSamples.Delivery();</code></example>
    public static DeliveryDetails Delivery() => DeliveryDetails.Create(
        NonBlankString.Create(" 42 Example Street ").Value, CountryCode.Create("de").Value,
        GeoCoordinate.Create(52.520008, 13.404954).Value,
        TimeInterval.Create(new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.FromHours(2)),
            new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.FromHours(2))).Value,
        EmailAddress.Create("Receiving@EXAMPLE.COM").Value).Value;

    /// <summary>Creates precise commercial values without assuming database decimal defaults for their JSON representation.</summary>
    /// <example><code>var offer = DomainModelSamples.Offer();</code></example>
    public static SupplierOffer Offer() => SupplierOffer.Create(NonBlankString.Create("Q-2048").Value,
        WebAddress.Create("https://supplier.example/quotes/2048#terms").Value,
        Percentage.Create(12.34567890123456789m).Value, FreightCharge.Create(2.501234567890123456789m).Value,
        ExchangeRate.Create(Currency.Euro, Currency.UsDollar, 1.081234567890123456789m).Value).Value;

    /// <summary>Supplies two distinct lines, including a unit price with twelve fractional digits.</summary>
    /// <example><code>order.ReplaceLines(DomainModelSamples.Lines(itemId));</code></example>
    public static ProposedLine[] Lines(CatalogItemId itemId) =>
    [
        new(PurchaseOrderLineId.Create(Guid.NewGuid()), itemId, 2, 12.123456789012m),
        new(PurchaseOrderLineId.Create(Guid.NewGuid()), itemId, 3, 5m)
    ];

    /// <summary>Checks every delivery and commercial component through value equality and explicit behavior.</summary>
    /// <example><code>DomainModelSamples.AssertValues(order.Delivery, order.Offer);</code></example>
    public static void AssertValues(DeliveryDetails delivery, SupplierOffer offer)
    {
        delivery.ShouldBe(Delivery());
        delivery.Country.Name.ShouldBe("Germany");
        delivery.Window.Start.Offset.ShouldBe(TimeSpan.Zero);
        delivery.Window.Duration.ShouldBe(TimeSpan.FromHours(2));
        offer.ShouldBe(Offer());
        offer.InvoiceRate.Convert(Money.Create(1m, Currency.Euro)).Value.Amount.ShouldBe(offer.InvoiceRate.Rate);
    }

    /// <summary>Checks persisted creation metadata and the aggregate's assigned concurrency token.</summary>
    /// <example><code>DomainModelSamples.AssertCreated(order);</code></example>
    public static void AssertCreated<T>(T entity) where T : class, IAuditable, IConcurrency
    {
        entity.AuditState.CreatedBy.ShouldBe("buyer");
        entity.AuditState.CreatedDate.ShouldNotBe(default);
        entity.AuditState.IsDeleted().ShouldBeFalse();
        entity.ConcurrencyVersion.ShouldNotBe(Guid.Empty);
    }

    /// <summary>Checks persisted creation and update metadata after an aggregate mutation.</summary>
    /// <example><code>DomainModelSamples.AssertUpdated(stock);</code></example>
    public static void AssertUpdated<T>(T entity) where T : class, IAuditable, IConcurrency
    {
        AssertCreated(entity);
        entity.AuditState.UpdatedBy.ShouldBe("buyer");
        entity.AuditState.UpdatedDate.ShouldNotBeNull();
        entity.AuditState.UpdatedDate.Value.ShouldBeGreaterThanOrEqualTo(entity.AuditState.CreatedDate);
    }

    /// <summary>Checks that deletion retained its audit identity and timestamp in the persisted root.</summary>
    /// <example><code>DomainModelSamples.AssertDeleted(item);</code></example>
    public static void AssertDeleted(IAuditable entity)
    {
        entity.AuditState.IsDeleted().ShouldBeTrue();
        entity.AuditState.Deleted.ShouldBe(true);
        entity.AuditState.DeletedBy.ShouldBe("buyer");
        entity.AuditState.DeletedDate.ShouldNotBeNull();
        entity.AuditState.CreatedBy.ShouldBe("buyer");
    }

    /// <summary>Checks that restoration cleared deletion metadata and retained the aggregate's audit and concurrency state.</summary>
    /// <example><code>DomainModelSamples.AssertRestored(order);</code></example>
    public static void AssertRestored<T>(T entity) where T : class, IAuditable, IConcurrency
    {
        AssertUpdated(entity);
        entity.AuditState.Deleted.ShouldBe(false);
        entity.AuditState.DeletedBy.ShouldBeNull();
        entity.AuditState.DeletedDate.ShouldBeNull();
        entity.AuditState.DeletedReason.ShouldBeNull();
    }

    /// <summary>Locates the checkout containing the source and documentation synchronization contracts.</summary>
    /// <example><code>var root = DomainModelSamples.RepositoryRoot();</code></example>
    public static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "bITdevKit.slnx"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    /// <summary>Checks that generated ActiveEntity models and configurations match their canonical input revisions.</summary>
    /// <example><code>DomainModelSamples.AssertSynchronizedSources();</code></example>
    public static void AssertSynchronizedSources()
    {
        var root = RepositoryRoot();
        var active = Path.Combine(root, "tests/Infrastructure.IntegrationTests/EntityFramework/DomainModel/Active");
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(active, "manifest.json")));
        foreach (var section in new[] { "sources", "generated" })
        {
            foreach (var entry in manifest.RootElement.GetProperty(section).EnumerateObject())
            {
                var path = Path.Combine(section == "sources" ? root : active, entry.Name);
                var content = File.ReadAllText(path).Replace("\r\n", "\n");
                Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content))).ShouldBe(entry.Value.GetString(),
                    "Regenerate the ActiveEntity counterpart with synchronize-active-model.py after changing the reference model.");
            }
        }
    }

    /// <summary>Checks that the guide contains the exact model and EF configuration bodies used for persistence.</summary>
    /// <example><code>DomainModelSamples.AssertSynchronizedDocumentation();</code></example>
    public static void AssertSynchronizedDocumentation()
    {
        var root = RepositoryRoot();
        var documents = new[] { "features-domain.md", "features-domain-aggregates.md", "features-domain-typedids.md" }
            .Select(name => File.ReadAllText(Path.Combine(root, "docs", name)));
        var snippets = Regex.Matches(string.Join("\n", documents),
            @"<!-- (?:purchasing|persistence|typed-id)-source: ([\w.]+) -->\s*```csharp\r?\n(.*?)\r?\n```", RegexOptions.Singleline)
            .ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value.Replace("\r\n", "\n").Trim());
        var model = Path.Combine(root, "tests/Domain.UnitTests/Domain/Model");
        var sources = new[]
        {
            "Catalog/CatalogItem.cs", "Catalog/CatalogItemId.cs", "Catalog/Sku.cs", "Inventory/Stock.cs", "Inventory/StockOnHand.cs",
            "Purchasing/PurchaseOrder.cs", "Purchasing/PurchaseOrderTypes.cs", "Purchasing/PurchaseOrderArrangements.cs",
            "Purchasing/PurchasingServices.cs", "Purchasing/Supplier.cs"
        }.Select(name => Path.Combine(model, name));
        var persistence = Path.Combine(root, "tests/Infrastructure.IntegrationTests/EntityFramework/DomainModel");
        sources = sources.Concat(new[] { "PurchasingDbContext.cs", "PurchasingValueConversions.cs", "PurchaseOrderConfiguration.cs",
            "SupplierConfiguration.cs", "CatalogItemConfiguration.cs", "StockConfiguration.cs" }.Select(name => Path.Combine(persistence, name)));
        foreach (var source in sources)
        {
            var body = string.Join("\n", File.ReadAllLines(source).Where(line =>
                !line.TrimStart().StartsWith("//", StringComparison.Ordinal) &&
                !line.StartsWith("namespace ", StringComparison.Ordinal) && !line.StartsWith("using ", StringComparison.Ordinal))).Trim();
            snippets[Path.GetFileName(source)].ShouldBe(body, $"The guide must match {Path.GetFileName(source)}.");
        }
    }
}
