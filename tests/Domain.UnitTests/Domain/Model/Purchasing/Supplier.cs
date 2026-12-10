// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Purchasing;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;

/// <summary>Owns the terms that govern orders placed with one supplier.</summary>
/// <example><code>var supplier = Supplier.Register(SupplierId.Create("SUP-2048"), "Harbor Supplies", 100m);</code></example>
[TypedEntityId<string>]
public sealed partial class Supplier : AuditableAggregateRoot<SupplierId>, IConcurrency
{
    private Supplier() { }

    /// <summary>Gets the supplier's nonblank display name.</summary>
    /// <example><code>var name = supplier.Name.Value;</code></example>
    public NonBlankString Name { get; private set; }

    /// <summary>Gets the current supplier terms.</summary>
    /// <example><code>var terms = supplier.Terms;</code></example>
    public SupplierTerms Terms { get; private set; }

    /// <summary>Gets the supplier directory's normalized contact mailbox, if supplied.</summary>
    /// <example><code>var mailbox = supplier.ContactEmail?.Value;</code></example>
    public SupplierEmailAddress ContactEmail { get; private set; }

    /// <summary>Gets or sets the persistence token used to detect conflicting supplier updates.</summary>
    /// <example><code>var expectedVersion = supplier.ConcurrencyVersion;</code></example>
    public Guid ConcurrencyVersion { get; set; }

    /// <summary>Registers a supplier with a preassigned ID, a nonblank name, and a nonnegative order limit.</summary>
    /// <example><code>var result = Supplier.Register(supplierId, "Harbor Supplies", 100m);</code></example>
    public static Result<Supplier> Register(SupplierId id, string name, decimal limitEur)
    {
        var supplierName = NonBlankString.Create(name);
        var limits = InclusiveRange<decimal>.Create(0m, limitEur);
        return id is null || id.IsEmpty || supplierName.IsFailure || limits.IsFailure
            ? Result<Supplier>.Failure("Assign a supplier ID, a name, and a nonnegative limit.")
            : Result<Supplier>.Success(new Supplier { Id = id, Name = supplierName.Value, Terms = new(id, true, limits.Value) });
    }

    /// <summary>Replaces the display name after validation, preserving the supplier's identity.</summary>
    /// <example><code>supplier.Rename("Harbor Industrial Supplies");</code></example>
    public Result<Supplier> Rename(string input)
    {
        var name = NonBlankString.Create(input);
        return name.IsFailure
            ? name.Wrap<Supplier>()
            : this.Change().Set(supplier => supplier.Name, name.Value)
                .Register(supplier => new SupplierRenamed(supplier.Id, name.Value)).Apply();
    }

    /// <summary>Sets the order limit and records an event when it changes.</summary>
    /// <example><code>supplier.ChangeLimit(250m);</code></example>
    public Result<Supplier> ChangeLimit(decimal limitEur)
    {
        var limits = InclusiveRange<decimal>.Create(0m, limitEur);
        if (limits.IsFailure)
        {
            return Result<Supplier>.Failure("The order limit must be nonnegative.");
        }

        return this.Change()
            .Set(supplier => supplier.Terms, this.Terms with { OrderLimitsEur = limits.Value })
            .Register(supplier => new SupplierLimitChanged(supplier.Id, limitEur))
            .Apply();
    }

    /// <summary>Replaces the contact after applying the supplier directory's email normalization policy.</summary>
    /// <example><code>supplier.ChangeContactEmail(" Buyer@Supplier.Example ");</code></example>
    public Result<Supplier> ChangeContactEmail(string input)
    {
        var address = SupplierEmailAddress.Create(input);
        return address.IsFailure
            ? address.Wrap<Supplier>()
            : this.Change().Set(supplier => supplier.ContactEmail, address.Value)
                .Register(supplier => new SupplierContactChanged(supplier.Id)).Apply();
    }
}

/// <summary>Records the supplier's accepted display name.</summary>
/// <example><code>var changes = supplier.DomainEvents.GetAll().OfType&lt;SupplierRenamed&gt;();</code></example>
public sealed class SupplierRenamed(SupplierId supplierId, NonBlankString name) : DomainEventBase
{
    /// <summary>Gets the supplier whose name changed.</summary>
    /// <example><code>var id = change.SupplierId;</code></example>
    public SupplierId SupplierId { get; } = supplierId;

    /// <summary>Gets the new validated supplier name.</summary>
    /// <example><code>var name = change.Name.Value;</code></example>
    public NonBlankString Name { get; } = name;
}

/// <summary>Records that the supplier's contact details changed.</summary>
/// <example><code>var changes = supplier.DomainEvents.GetAll().OfType&lt;SupplierContactChanged&gt;();</code></example>
public sealed class SupplierContactChanged(SupplierId supplierId) : DomainEventBase
{
    /// <summary>Gets the supplier whose contact changed.</summary>
    /// <example><code>var id = change.SupplierId;</code></example>
    public SupplierId SupplierId { get; } = supplierId;
}

/// <summary>Records a supplier's new order limit.</summary>
/// <example><code>var changes = supplier.DomainEvents.GetAll().OfType&lt;SupplierLimitChanged&gt;();</code></example>
public sealed class SupplierLimitChanged(SupplierId supplierId, decimal limitEur) : DomainEventBase
{
    /// <summary>Gets the supplier whose terms changed.</summary>
    /// <example><code>var id = change.SupplierId;</code></example>
    public SupplierId SupplierId { get; } = supplierId;

    /// <summary>Gets the new EUR order limit.</summary>
    /// <example><code>var limit = change.LimitEur;</code></example>
    public decimal LimitEur { get; } = limitEur;
}
