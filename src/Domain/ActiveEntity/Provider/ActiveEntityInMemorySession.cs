// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain;

using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;

/// <summary>Shares an owned in-memory transaction across the providers in one service scope.</summary>
/// <example><code>var session = new ActiveEntityInMemorySession();</code></example>
public sealed class ActiveEntityInMemorySession : IDisposable
{
    private static readonly object CommitGate = new();
    private readonly object gate = new();
    private Transaction transaction;
    private int writes;
    private bool disposed;

    internal Result<IDatabaseTransaction> Begin<TEntity>(object owner, InMemoryContext<TEntity> storage, CancellationToken cancellationToken)
        where TEntity : class, IEntity
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            if (this.transaction is not null || this.writes > 0)
            {
                return Result<IDatabaseTransaction>.Failure(new InvalidOperationError("The scope already has an active transaction or write."));
            }

            this.transaction = new Transaction(owner);
            this.transaction.GetSnapshot(storage);
            return Result<IDatabaseTransaction>.Success(this.transaction);
        }
    }

    internal InMemoryContext<TEntity> GetContext<TEntity>(InMemoryContext<TEntity> storage)
        where TEntity : class, IEntity
    {
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            return this.transaction?.GetSnapshot(storage) ?? storage;
        }
    }

    internal IDisposable EnterWrite()
    {
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            this.writes++;
            return new WriteLease(this);
        }
    }

    internal void OnRollback(Action restore)
    {
        lock (this.gate)
        {
            this.transaction?.Restore.Add(restore);
        }
    }

    internal void OnCommitted(Action complete)
    {
        lock (this.gate)
        {
            if (this.transaction is { } active) active.Complete.Add(complete);
            else complete();
        }
    }

    internal Result Complete(object owner, bool commit, CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            if (this.transaction is not { } active || !ReferenceEquals(active.Owner, owner))
            {
                return Result.Failure(new InvalidOperationError("There is no owned in-memory transaction."));
            }

            if (this.writes > 0)
            {
                return Result.Failure(new InvalidOperationError("Wait for pending writes before completing the transaction."));
            }

            if (commit)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (active.TryPublish(cancellationToken))
                {
                    this.transaction = null;
                    foreach (var complete in active.Complete) complete();
                    return Result.Success();
                }
            }

            this.Abort();
            return commit ? Result.Failure(new ConcurrencyError("The in-memory data changed during the transaction.")) : Result.Success();
        }
    }

    /// <summary>Discards an uncommitted transaction and restores caller identities and versions.</summary>
    /// <example><code>session.Dispose();</code></example>
    public void Dispose()
    {
        lock (this.gate)
        {
            this.disposed = true;
            if (this.writes == 0)
            {
                this.Abort();
            }
        }
    }

    private void Abort()
    {
        var active = this.transaction;
        this.transaction = null;
        if (active is not null)
        {
            for (var index = active.Restore.Count - 1; index >= 0; index--)
            {
                active.Restore[index]();
            }
        }
    }

    private void ReleaseWrite()
    {
        lock (this.gate)
        {
            this.writes--;
            if (this.disposed && this.writes == 0)
            {
                this.Abort();
            }
        }
    }

    private sealed class WriteLease(ActiveEntityInMemorySession session) : IDisposable
    {
        public void Dispose() => session.ReleaseWrite();
    }

    private sealed class Transaction(object owner) : IDatabaseTransaction
    {
        private readonly Dictionary<object, Table> tables = new(ReferenceEqualityComparer.Instance);

        public object Owner { get; } = owner;

        public List<Action> Restore { get; } = [];

        public List<Action> Complete { get; } = [];

        public InMemoryContext<TEntity> GetSnapshot<TEntity>(InMemoryContext<TEntity> storage)
            where TEntity : class, IEntity
        {
            if (!this.tables.TryGetValue(storage, out var table))
            {
                lock (storage.GetGate())
                {
                    var revision = storage.GetRevision();
                    var snapshot = storage.CreateSnapshot();
                    table = new Table(storage.GetGate(), snapshot,
                        () => storage.GetRevision() == revision,
                        () =>
                        {
                            if (snapshot.GetRevision() != 0)
                            {
                                storage.Publish(snapshot);
                            }
                        });
                    this.tables.Add(storage, table);
                }
            }

            return (InMemoryContext<TEntity>)table.Snapshot;
        }

        public bool TryPublish(CancellationToken cancellationToken)
        {
            var tablesToCommit = this.tables.Values.ToArray();
            lock (CommitGate)
            {
                var acquired = 0;
                try
                {
                    // Readers use the same table gates. Hold them all until publication is complete.
                    for (; acquired < tablesToCommit.Length; acquired++)
                    {
                        Monitor.Enter(tablesToCommit[acquired].Gate);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (tablesToCommit.Any(table => !table.IsCurrent()))
                    {
                        return false;
                    }

                    foreach (var table in tablesToCommit)
                    {
                        table.Publish();
                    }

                    return true;
                }
                finally
                {
                    for (var index = acquired - 1; index >= 0; index--)
                    {
                        Monitor.Exit(tablesToCommit[index].Gate);
                    }
                }
            }
        }

        public Task ExecuteScopedAsync(Func<Task> action, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return action();
        }

        public Task<TEntity> ExecuteScopedAsync<TEntity>(Func<Task<TEntity>> action, CancellationToken cancellationToken = default)
            where TEntity : class, IEntity
        {
            cancellationToken.ThrowIfCancellationRequested();
            return action();
        }

        private sealed record Table(object Gate, object Snapshot, Func<bool> IsCurrent, Action Publish);
    }
}
