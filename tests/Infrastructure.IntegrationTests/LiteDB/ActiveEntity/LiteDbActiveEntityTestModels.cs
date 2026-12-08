// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.LiteDB.ActiveEntity;

using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Common;

[ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl)]
public partial class LedgerEntry : ActiveEntity<LedgerEntry, Guid>, IConcurrency, IAuditable
{
    /// <summary>Gets the callback recorder for the current test execution flow.</summary>
    public static AsyncLocal<List<string>> CallbackStages { get; } = new();

    public string Name { get; set; }

    public int Amount { get; set; }

    public Guid ConcurrencyVersion { get; set; }

    public DateTime RecordedAt { get; set; }

    public decimal Balance { get; set; }

    public byte[] Content { get; set; }

    public LedgerAddress Address { get; set; }

    public AuditState AuditState { get; set; } = new();

    public LedgerItem<Guid> Reference { get; set; }

    protected override Task<Result> OnBeforeUpsertAsync(IActiveEntityEntityProvider<LedgerEntry, Guid> provider, CancellationToken ct)
    {
        CallbackStages.Value?.Add("before-upsert");
        return Task.FromResult(Result.Success());
    }

    protected override Task<Result> OnBeforeInsertAsync(IActiveEntityEntityProvider<LedgerEntry, Guid> provider, CancellationToken ct)
    {
        CallbackStages.Value?.Add("before-insert");
        return Task.FromResult(Result.Success());
    }

    protected override Task<Result> OnAfterInsertAsync(IActiveEntityEntityProvider<LedgerEntry, Guid> provider, CancellationToken ct)
    {
        CallbackStages.Value?.Add("after-insert");
        return Task.FromResult(Result.Success());
    }

    protected override Task<Result> OnAfterUpsertAsync(IActiveEntityEntityProvider<LedgerEntry, Guid> provider, CancellationToken ct)
    {
        CallbackStages.Value?.Add("after-upsert");
        return Task.FromResult(Result.Success());
    }
}

public class LedgerAddress
{
    public string City { get; set; }
}

/// <summary>Exercises generated GUID keys and query ordering across providers.</summary>
/// <example><code>var entry = new TypedLedgerEntry { Id = TypedLedgerEntryId.Create() };</code></example>
[ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl)]
[TypedEntityId<Guid>]
public partial class TypedLedgerEntry : ActiveEntity<TypedLedgerEntry, TypedLedgerEntryId>
{
    /// <summary>Gets or sets the entry's selection group.</summary>
    /// <example><code>entry.Name = "open";</code></example>
    public string Name { get; set; }

    /// <summary>Gets or sets the sort key within a group.</summary>
    /// <example><code>entry.Rank = 20;</code></example>
    public int Rank { get; set; }
}

[TypedEntityId<int>]
public partial class IntegerLedgerEntry : ActiveEntity<IntegerLedgerEntry, IntegerLedgerEntryId>
{
    public string Name { get; set; }
}

[TypedEntityId<long>]
public partial class LongLedgerEntry : ActiveEntity<LongLedgerEntry, LongLedgerEntryId>
{
    public string Name { get; set; }
}

[TypedEntityId<string>]
public partial class StringLedgerEntry : ActiveEntity<StringLedgerEntry, StringLedgerEntryId>
{
    public string Name { get; set; }
}

/// <summary>Exercises handwritten string identities alongside the source-generated model.</summary>
/// <example><code>var entry = new HandwrittenStringLedgerEntry();</code></example>
public class HandwrittenStringLedgerEntry : ActiveEntity<HandwrittenStringLedgerEntry, HandwrittenStringLedgerEntryId>;

/// <summary>A handwritten string identity with the provider's required factory shape.</summary>
/// <example><code>var id = HandwrittenStringLedgerEntryId.Create("ledger-1");</code></example>
public class HandwrittenStringLedgerEntryId : EntityId<string>
{
    /// <inheritdoc />
    public override string Value { get; protected set; }

    /// <summary>Wraps the supplied string identity.</summary>
    /// <example><code>var id = HandwrittenStringLedgerEntryId.Create("ledger-1");</code></example>
    public static HandwrittenStringLedgerEntryId Create(string value) => new() { Value = value };

    /// <inheritdoc />
    protected override IEnumerable<object> GetAtomicValues() => [this.Value];
}

public class LedgerItem<TId> : ActiveEntity<LedgerItem<TId>, TId>
{
    public string Name { get; set; }
}

public class LedgerEvent : DomainEventBase;
