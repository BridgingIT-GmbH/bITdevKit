// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.LiteDb;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;

public sealed partial class LiteDbActiveEntityProvider<TEntity, TId>
    where TEntity : class, IEntity
{
    private enum WriteMode { Insert, Update, Upsert }

    private async Task<Result<TEntity>> WriteEntityAsync(TEntity entity, ActiveEntityCallbackOptions<TEntity, TId> callbacks, WriteMode mode, CancellationToken cancellationToken)
    {
        var result = await this.UpsertCoreAsync(entity, callbacks, mode, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Result<TEntity>.Success(result.Value.entity) : Result<TEntity>.Failure(result);
    }

    private Task<Result<(TEntity entity, RepositoryActionResult action)>> UpsertCoreAsync(TEntity entity,
        ActiveEntityCallbackOptions<TEntity, TId> callbacks, WriteMode mode, CancellationToken cancellationToken) =>
        this.GuardAsync(() => this.session.ExecuteAsync(async () =>
        {
            if (entity is null)
            {
                return Result<(TEntity entity, RepositoryActionResult action)>.Failure(new InvalidInputError("An entity is required."));
            }

            var existing = await this.NativeAsync((db, query) => LiteDbActiveEntityMapping<TId>.IsDefault(entity.Id)
                ? null : db.GetCollection<BsonDocument>(this.settings.CollectionName).FindById(LiteDbActiveEntityMapping<TId>.ToBson(entity.Id)), cancellationToken).ConfigureAwait(false);
            var isNew = existing is null;
            if (mode == WriteMode.Insert && !isNew) { throw new LiteDbProviderException(new ConflictError("The entity already exists.")); }

            if (mode == WriteMode.Update && isNew) { throw new LiteDbProviderException(new NotFoundError()); }

            if (entity is IAuditable audited) this.session.TrackAuditState(audited);
            await this.CallbackAsync(callbacks?.BeforeWriteAsync, cancellationToken).ConfigureAwait(false);
            await this.CallbackAsync(callbacks?.BeforeUpsertAsync, cancellationToken).ConfigureAwait(false);
            await this.CallbackAsync(isNew ? callbacks?.BeforeInsertAsync : callbacks?.BeforeUpdateAsync, cancellationToken).ConfigureAwait(false);
            await this.NativeAsync((db, query) =>
            {
                var collection = db.GetCollection<BsonDocument>(this.settings.CollectionName, LiteDbActiveEntityMapping<TId>.AutoId);
                BsonDocument stored = null;
                if (!isNew)
                {
                    stored = collection.FindById(LiteDbActiveEntityMapping<TId>.ToBson(entity.Id))
                        ?? throw new LiteDbProviderException(new NotFoundError());
                    this.CheckConcurrency(entity, stored);
                    if (query.IsDeleted(db, stored) && !(mode == WriteMode.Update && query.DeletionPolicy.GetDeletedState(entity) == false))
                    {
                        throw new LiteDbProviderException(new NotFoundError());
                    }
                }
                else
                {
                    this.session.TrackIdentity(entity);
                    if (this.settings.IdGenerator?.IsNew(entity.Id) == true)
                    {
                        this.settings.IdGenerator.SetNew(entity);
                    }
                }

                this.AdvanceVersion(entity);
                var document = db.Mapper.ToDocument(entity);
                if (isNew)
                {
                    LiteDbActiveEntityMapping<TId>.PrepareId(entity, document);
                    if (document.ContainsKey("_id") && collection.FindById(document["_id"]) is not null)
                    {
                        throw new LiteDbProviderException(new ConflictError("The entity already exists."));
                    }

                    var id = collection.Insert(document);
                    entity.Id = LiteDbActiveEntityMapping<TId>.FromBson(id);
                }
                else
                {
                    if (entity is IAuditable auditable)
                    {
                        this.PreserveCreationAudit(db, auditable.AuditState, stored, document, mode);
                    }

                    if (!collection.Update(document)) { throw new LiteDbProviderException(new NotFoundError()); }
                }

                return true;
            }, cancellationToken).ConfigureAwait(false);
            await this.CallbackAsync(isNew ? callbacks?.AfterInsertAsync : callbacks?.AfterUpdateAsync, cancellationToken).ConfigureAwait(false);
            await this.CallbackAsync(callbacks?.AfterUpsertAsync, cancellationToken).ConfigureAwait(false);
            await this.NativeAsync((db, query) =>
            {
                var persisted = db.GetCollection<BsonDocument>(this.settings.CollectionName).FindById(LiteDbActiveEntityMapping<TId>.ToBson(entity.Id));
                this.session.CaptureMutation(db, entity, existing, persisted, this.settings.CollectionName, isNew ? "Insert" : "Update", "ActiveEntity");
                return true;
            }, cancellationToken).ConfigureAwait(false);
            return Result<(TEntity entity, RepositoryActionResult action)>.Success((entity, isNew ? RepositoryActionResult.Inserted : RepositoryActionResult.Updated));
        }, true, cancellationToken));

    private BsonDocument MarkDeleted(LiteDatabase database, TEntity entity, BsonDocument stored, ActiveEntityDeletionPolicy policy)
    {
        var mapping = database.GetCollection<TEntity>(this.settings.CollectionName).EntityMapper;
        var persisted = database.Mapper.ToObject<TEntity>(stored);
        var result = policy.MarkDeleted(persisted);
        if (result.IsFailure) throw new LiteDbProviderException(result.Errors.First());

        // Patch stored state so a detached delete cannot overwrite fields or unloaded references.
        var updated = new BsonDocument(stored.ToDictionary(field => field.Key, field => field.Value));
        if (policy.Kind == ActiveEntityDeletionKind.DeletedFlag)
        {
            var deleted = LiteDbActiveEntityMapping.GetMappedMember(mapping, nameof(ISoftDeletable.Deleted));
            updated[deleted.FieldName] = true;
            this.session.OnCommitted(() => ((ISoftDeletable)entity).SetDeleted());
        }
        else if (persisted is IAuditable auditable)
        {
            var audit = LiteDbActiveEntityMapping.GetMappedMember(mapping, nameof(IAuditable.AuditState));
            updated[audit.FieldName] = audit.Serialize?.Invoke(auditable.AuditState, database.Mapper)
                ?? database.Mapper.Serialize(auditable.AuditState);
        }

        if (entity is IConcurrency concurrency)
        {
            this.AdvanceVersion(entity);
            var version = LiteDbActiveEntityMapping.GetMappedMember(mapping, nameof(IConcurrency.ConcurrencyVersion));
            updated[version.FieldName] = version.Serialize?.Invoke(concurrency.ConcurrencyVersion, database.Mapper)
                ?? database.Mapper.Serialize(concurrency.ConcurrencyVersion);
        }

        return updated;
    }

    private void PreserveCreationAudit(LiteDatabase database, AuditState auditState, BsonDocument stored, BsonDocument updated, WriteMode mode)
    {
        var mapping = database.GetCollection<TEntity>(this.settings.CollectionName).EntityMapper;
        var stateField = LiteDbActiveEntityMapping.GetMappedMember(mapping, nameof(IAuditable.AuditState)).FieldName;
        if (stored[stateField] is not BsonDocument previous)
        {
            return;
        }

        if (updated[stateField] is not BsonDocument current)
        {
            updated[stateField] = previous;
            return;
        }

        var auditMapping = database.GetCollection<AuditState>(this.settings.CollectionName).EntityMapper;
        var createdBy = LiteDbActiveEntityMapping.GetMappedMember(auditMapping, nameof(AuditState.CreatedBy)).FieldName;
        var createdDate = LiteDbActiveEntityMapping.GetMappedMember(auditMapping, nameof(AuditState.CreatedDate)).FieldName;
        // The current upsert behavior stamps a detached entity with empty audit history as a creation.
        if (mode == WriteMode.Upsert && auditState is { UpdatedBy: null } && auditState.UpdatedDate == auditState.CreatedDate &&
            current.ContainsKey(createdBy) && (current[createdBy] != previous[createdBy] || current[createdDate] != previous[createdDate]))
        {
            var updatedBy = LiteDbActiveEntityMapping.GetMappedMember(auditMapping, nameof(AuditState.UpdatedBy)).FieldName;
            current[updatedBy] = current[createdBy];
        }

        foreach (var name in new[] { nameof(AuditState.CreatedBy), nameof(AuditState.CreatedDate), nameof(AuditState.CreatedDescription) })
        {
            var field = LiteDbActiveEntityMapping.GetMappedMember(auditMapping, name).FieldName;
            if (previous.ContainsKey(field))
            {
                current[field] = previous[field];
            }
            else
            {
                current.Remove(field);
            }
        }
    }

    private async Task CallbackAsync(Func<IActiveEntityEntityProvider<TEntity, TId>, CancellationToken, Task<Result>> callback, CancellationToken cancellationToken)
    {
        if (callback is not null)
        {
            var result = await callback(this, cancellationToken).ConfigureAwait(false);
            if (result.IsFailure) { throw new LiteDbProviderException(result); }
        }
    }

    private void CheckConcurrency(TEntity entity, BsonDocument stored)
    {
        if (this.settings.EnableOptimisticConcurrency && entity is IConcurrency concurrency)
        {
            var current = this.session.Mapper.ToObject<TEntity>(stored) as IConcurrency;
            if (current!.ConcurrencyVersion != concurrency.ConcurrencyVersion)
            {
                throw new LiteDbProviderException(new ConcurrencyError("The stored entity has a different concurrency version."));
            }
        }
    }

    private void AdvanceVersion(TEntity entity)
    {
        if (entity is IConcurrency concurrency)
        {
            this.session.TrackVersion(concurrency);
            concurrency.ConcurrencyVersion = this.settings.VersionGenerator();
        }
    }
}
