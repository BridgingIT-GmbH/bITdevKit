// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain;

using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;
using BridgingIT.DevKit.Domain.Repositories;

/// <summary>
/// Provides a fluent DSL for building queries against an ActiveEntity entity.
/// This DSL wraps the underlying ActiveEntity static methods (FindOne, FindAll, Exists, Count, ProjectAll, etc.)
/// and ensures all results are returned as <see cref="Result{T}"/> or <see cref="ResultPaged{T}"/>.
/// Each composition method returns a new query so the original can be reused.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <typeparam name="TId">The entity ID type.</typeparam>
/// <example><code>var filtered = query.Where(entity => entity.Id == id).Take(10);</code></example>
public abstract class ActiveEntityQueryBase<TEntity, TId>
    where TEntity : ActiveEntity<TEntity, TId>
{
    private List<ISpecification<TEntity>> specifications = [];
    private (int Page, int PageSize)? modelPaging;

    /// <summary>
    /// Stores the options accumulated by this active-entity query.
    /// </summary>
    /// <example><code>var limit = this.options.Take;</code></example>
    protected FindOptions<TEntity> options { get; private set; } = new();

    /// <summary>Appends filter criteria and read options, and replaces the branch's paging window.</summary>
    /// <example><code>var filtered = Customer.Query(context).Where(c => c.IsActive).Apply(filter);</code></example>
    public ActiveEntityQueryBase<TEntity, TId> Apply(FilterModel filter)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var query = this.Fork();
        var modelOptions = FindOptionsBuilder.BuildFilterOptions<TEntity>(filter);
        query.specifications.AddRange(SpecificationBuilder.Build<TEntity>(filter));
        query.options.Orders = [.. query.options.Orders, .. modelOptions.Orders];
        query.options.Includes = [.. query.options.Includes, .. modelOptions.Includes];
        query.options.NoTracking = modelOptions.NoTracking;
        query.options.Hierarchy = modelOptions.Hierarchy ?? query.options.Hierarchy;
        query.options.Skip = null;
        query.options.Take = null;
        query.modelPaging = (filter.Page, filter.PageSize);

        return query;
    }

    /// <summary>
    /// Adds a filter to the query using a LINQ expression.
    /// </summary>
    /// <param name="predicate">The filter expression.</param>
    /// <returns>The query instance for chaining.</returns>
    /// <example>
    /// var result = await Customer.Query()
    ///     .Where(c => c.LastName == "Doe")
    ///     .ToListAsync();
    /// </example>
    public ActiveEntityQueryBase<TEntity, TId> Where(Expression<Func<TEntity, bool>> predicate)
    {
        return this.Where(new Specification<TEntity>(predicate));
    }

    /// <summary>
    /// Adds a filter to the query using a specification.
    /// </summary>
    /// <param name="specification">The specification to apply.</param>
    /// <returns>The query instance for chaining.</returns>
    /// <example>
    /// var result = await Customer.Query()
    ///     .Where(Customer.Specifications.IsActiveEquals(true))
    ///     .ToListAsync();
    /// </example>
    public ActiveEntityQueryBase<TEntity, TId> Where(ISpecification<TEntity> specification)
    {
        var query = this.Fork();
        query.specifications.Add(specification);
        return query;
    }

    /// <summary>
    /// Adds multiple filters to the query using specifications.
    /// </summary>
    /// <param name="specifications">The specifications to apply.</param>
    /// <returns>The query instance for chaining.</returns>
    /// <example>
    /// var result = await Customer.Query()
    ///     .Where(
    ///         Customer.Specifications.LastNameEquals("Doe"),
    ///         Customer.Specifications.IsActiveEquals(true))
    ///     .ToListAsync();
    /// </example>
    public ActiveEntityQueryBase<TEntity, TId> Where(params ISpecification<TEntity>[] specifications)
    {
        if (specifications is not { Length: > 0 })
        {
            return this;
        }

        var query = this.Fork();
        query.specifications.AddRange(specifications);
        return query;
    }

    /// <summary>
    /// Combines the last filter with another specification using logical AND.
    /// </summary>
    /// <param name="specification">The specification to combine.</param>
    /// <returns>The query instance for chaining.</returns>
    /// <example>
    /// var result = await Customer.Query()
    ///     .Where(Customer.Specifications.LastNameEquals("Doe"))
    ///     .And(Customer.Specifications.IsActiveEquals(true))
    ///     .ToListAsync();
    /// </example>
    public ActiveEntityQueryBase<TEntity, TId> And(ISpecification<TEntity> specification)
    {
        if (this.specifications.Count == 0)
        {
            return this.Where(specification);
        }

        var query = this.Fork();
        query.specifications[^1] = query.specifications[^1].And(specification);
        return query;
    }

    /// <summary>
    /// Combines the last filter with another specification using logical OR.
    /// </summary>
    /// <param name="specification">The specification to combine.</param>
    /// <returns>The query instance for chaining.</returns>
    /// <example>
    /// var result = await Customer.Query()
    ///     .Where(Customer.Specifications.LastNameEquals("Doe"))
    ///     .Or(Customer.Specifications.LastNameEquals("Smith"))
    ///     .ToListAsync();
    /// </example>
    public ActiveEntityQueryBase<TEntity, TId> Or(ISpecification<TEntity> specification)
    {
        if (this.specifications.Count == 0)
        {
            return this.Where(specification);
        }

        var query = this.Fork();
        query.specifications[^1] = query.specifications[^1].Or(specification);
        return query;
    }

    /// <summary>
    /// Adds an include for eager loading of a navigation property.
    /// </summary>
    /// <param name="navigation">The navigation property to include.</param>
    /// <returns>The query instance for chaining.</returns>
    /// <example>
    /// var result = await Customer.Query()
    ///     .Include(c => c.Orders)
    ///     .Include(c => c.Reviews)
    ///     .ToListAsync();
    /// </example>
    public ActiveEntityQueryBase<TEntity, TId> Include(Expression<Func<TEntity, object>> navigation)
    {
        var query = this.Fork();
        query.options.AddInclude(new IncludeOption<TEntity>(navigation));
        return query;
    }

    /// <summary>
    /// Orders the query results ascending by the given key selector.
    /// </summary>
    /// <param name="keySelector">The key selector expression.</param>
    /// <returns>The query instance for chaining.</returns>
    /// <example>
    /// var result = await Customer.Query()
    ///     .OrderBy(c => c.LastName)
    ///     .ToListAsync();
    /// </example>
    public ActiveEntityQueryBase<TEntity, TId> OrderBy(Expression<Func<TEntity, object>> keySelector)
    {
        var query = this.Fork();
        query.options.AddOrder(new OrderOption<TEntity>(keySelector));
        return query;
    }

    /// <summary>
    /// Orders the query results descending by the given key selector.
    /// </summary>
    /// <param name="keySelector">The key selector expression.</param>
    /// <returns>The query instance for chaining.</returns>
    /// <example>
    /// var result = await Customer.Query()
    ///     .OrderByDescending(c => c.LastName)
    ///     .ToListAsync();
    /// </example>
    public ActiveEntityQueryBase<TEntity, TId> OrderByDescending(Expression<Func<TEntity, object>> keySelector)
    {
        var query = this.Fork();
        query.options.AddOrder(new OrderOption<TEntity>(keySelector, OrderDirection.Descending));
        return query;
    }

    /// <summary>
    /// Skips the given number of results.
    /// </summary>
    public ActiveEntityQueryBase<TEntity, TId> Skip(int count)
    {
        var query = this.Fork();
        query.options.Skip = count;
        return query;
    }

    /// <summary>
    /// Takes the given number of results.
    /// </summary>
    public ActiveEntityQueryBase<TEntity, TId> Take(int count)
    {
        var query = this.Fork();
        query.options.Take = count;
        return query;
    }

    // --- Abstract methods to be implemented by generated per-entity query classes ---

    /// <summary>
    /// Finds all entities matching the supplied specifications.
    /// </summary>
    /// <param name="specs">The specifications used to filter entities.</param>
    /// <param name="options">The options controlling the operation.</param>
    /// <param name="ct">The token used to cancel the asynchronous operation.</param>
    /// <returns>A task that returns the operation result.</returns>
    protected abstract Task<Result<IEnumerable<TEntity>>> FindAllInternal(
        IEnumerable<ISpecification<TEntity>> specs,
        FindOptions<TEntity> options,
        CancellationToken ct);

    /// <summary>
    /// Finds a page of entities matching the supplied specifications.
    /// </summary>
    /// <param name="specs">The specifications used to filter entities.</param>
    /// <param name="options">The options controlling the operation.</param>
    /// <param name="ct">The token used to cancel the asynchronous operation.</param>
    /// <returns>A task that returns the operation result.</returns>
    protected abstract Task<ResultPaged<TEntity>> FindAllPagedInternal(
        IEnumerable<ISpecification<TEntity>> specs,
        FindOptions<TEntity> options,
        CancellationToken ct);

    /// <summary>
    /// Finds one entity matching the supplied specifications.
    /// </summary>
    /// <param name="specs">The specifications used to filter entities.</param>
    /// <param name="options">The options controlling the operation.</param>
    /// <param name="ct">The token used to cancel the asynchronous operation.</param>
    /// <returns>A task that returns the operation result.</returns>
    protected abstract Task<Result<TEntity>> FindOneInternal(
        IEnumerable<ISpecification<TEntity>> specs,
        FindOptions<TEntity> options,
        CancellationToken ct);

    /// <summary>
    /// Determines whether an entity matches the supplied specifications.
    /// </summary>
    /// <param name="specs">The specifications used to filter entities.</param>
    /// <param name="options">The options controlling the operation.</param>
    /// <param name="ct">The token used to cancel the asynchronous operation.</param>
    /// <returns>A task that returns the operation result.</returns>
    protected abstract Task<Result<bool>> ExistsInternal(
        IEnumerable<ISpecification<TEntity>> specs,
        FindOptions<TEntity> options,
        CancellationToken ct);

    /// <summary>
    /// Counts entities matching the supplied specifications.
    /// </summary>
    /// <param name="specs">The specifications used to filter entities.</param>
    /// <param name="options">The options controlling the operation.</param>
    /// <param name="ct">The token used to cancel the asynchronous operation.</param>
    /// <returns>A task that returns the operation result.</returns>
    protected abstract Task<Result<long>> CountInternal(
        IEnumerable<ISpecification<TEntity>> specs,
        FindOptions<TEntity> options,
        CancellationToken ct);

    /// <summary>
    /// Projects all entities matching the supplied specifications.
    /// </summary>
    /// <typeparam name="TProjection">The projection type.</typeparam>
    /// <param name="specs">The specifications used to filter entities.</param>
    /// <param name="selector">The expression that projects each matching entity.</param>
    /// <param name="options">The options controlling the operation.</param>
    /// <param name="ct">The token used to cancel the asynchronous operation.</param>
    /// <returns>A task that returns the operation result.</returns>
    protected abstract Task<Result<IEnumerable<TProjection>>> ProjectAllInternal<TProjection>(
        IEnumerable<ISpecification<TEntity>> specs,
        Expression<Func<TEntity, TProjection>> selector,
        FindOptions<TEntity> options,
        CancellationToken ct);

    /// <summary>
    /// Projects a page of entities matching the supplied specifications.
    /// </summary>
    /// <typeparam name="TProjection">The projection type.</typeparam>
    /// <param name="specs">The specifications used to filter entities.</param>
    /// <param name="selector">The expression that projects each matching entity.</param>
    /// <param name="options">The options controlling the operation.</param>
    /// <param name="ct">The token used to cancel the asynchronous operation.</param>
    /// <returns>A task that returns the operation result.</returns>
    protected abstract Task<ResultPaged<TProjection>> ProjectAllPagedInternal<TProjection>(
        IEnumerable<ISpecification<TEntity>> specs,
        Expression<Func<TEntity, TProjection>> selector,
        FindOptions<TEntity> options,
        CancellationToken ct);

    /// <summary>Executes an ID query through the entity's configured context.</summary>
    protected abstract Task<Result<IEnumerable<TId>>> FindAllIdsInternal(
        IEnumerable<ISpecification<TEntity>> specs, FindOptions<TEntity> options, CancellationToken ct);

    /// <summary>Executes a paged ID query through the entity's configured context.</summary>
    protected abstract Task<ResultPaged<TId>> FindAllIdsPagedInternal(
        IEnumerable<ISpecification<TEntity>> specs, FindOptions<TEntity> options, CancellationToken ct);

    // --- Execution methods (all return Result<T>) ---

    /// <summary>
    /// Executes the query and returns all matching entities.
    /// </summary>
    public Task<Result<IEnumerable<TEntity>>> ToListAsync(CancellationToken ct = default) =>
        this.ExecuteAsync(o => this.FindAllInternal(this.specifications, o, ct), error => Result<IEnumerable<TEntity>>.Failure(error));

    /// <summary>
    /// Executes the query and returns a paged result of matching entities.
    /// </summary>
    public Task<ResultPaged<TEntity>> ToPagedListAsync(CancellationToken ct = default) =>
        this.ExecuteAsync(o => this.FindAllPagedInternal(this.specifications, o, ct), error => ResultPaged<TEntity>.Failure(error), paged: true);

    /// <summary>Returns the typed IDs in the query window.</summary>
    /// <example><code>var ids = await query.ToIdsAsync(ct);</code></example>
    public Task<Result<IEnumerable<TId>>> ToIdsAsync(CancellationToken ct = default) =>
        this.ExecuteAsync(o => this.FindAllIdsInternal(this.specifications, o, ct), error => Result<IEnumerable<TId>>.Failure(error));

    /// <summary>Returns a page of typed IDs and the total matching count.</summary>
    /// <example><code>var ids = await query.ToPagedIdsAsync(ct);</code></example>
    public Task<ResultPaged<TId>> ToPagedIdsAsync(CancellationToken ct = default) =>
        this.ExecuteAsync(o => this.FindAllIdsPagedInternal(this.specifications, o, ct), error => ResultPaged<TId>.Failure(error), paged: true);

    /// <summary>
    /// Returns the first matching entity or null if none found.
    /// </summary>
    public Task<Result<TEntity>> FirstOrDefaultAsync(CancellationToken ct = default) =>
        this.ExecuteAsync(o => this.FindOneInternal(this.specifications, o, ct), error => Result<TEntity>.Failure(error), first: true);

    /// <summary>
    /// Returns the first matching entity or fails with <see cref="NotFoundError"/> if none found.
    /// </summary>
    public async Task<Result<TEntity>> FirstAsync(CancellationToken ct = default)
    {
        var result = await this.FirstOrDefaultAsync(ct).AnyContext();
        if (result.IsSuccess && result.Value == null)
        {
            return Result<TEntity>.Failure(new NotFoundError(typeof(TEntity).Name));
        }

        return result;
    }

    /// <summary>
    /// Returns true if any entity matches the query.
    /// </summary>
    public Task<Result<bool>> AnyAsync(CancellationToken ct = default) =>
        this.ExecuteAsync(o => this.ExistsInternal(this.specifications, o, ct), error => Result<bool>.Failure(error));

    /// <summary>
    /// Returns the count of entities matching the query.
    /// </summary>
    public Task<Result<long>> CountAsync(CancellationToken ct = default) =>
        this.ExecuteAsync(o => this.CountInternal(this.specifications, o, ct), error => Result<long>.Failure(error));

    /// <summary>
    /// Projects all matching entities into a new shape.
    /// </summary>
    public Task<Result<IEnumerable<TProjection>>> ProjectAllAsync<TProjection>(
        Expression<Func<TEntity, TProjection>> projection,
        CancellationToken ct = default) =>
        this.ExecuteAsync(o => this.ProjectAllInternal(this.specifications, projection, o, ct), error => Result<IEnumerable<TProjection>>.Failure(error));

    /// <summary>
    /// Projects all matching entities into a new shape with paging.
    /// </summary>
    public Task<ResultPaged<TProjection>> ProjectAllPagedAsync<TProjection>(
        Expression<Func<TEntity, TProjection>> projection,
        CancellationToken ct = default) =>
        this.ExecuteAsync(o => this.ProjectAllPagedInternal(this.specifications, projection, o, ct), error => ResultPaged<TProjection>.Failure(error), paged: true);

    private ActiveEntityQueryBase<TEntity, TId> Fork()
    {
        var query = (ActiveEntityQueryBase<TEntity, TId>)this.MemberwiseClone();
        query.specifications = [.. this.specifications];
        query.options = this.CopyOptions();
        return query;
    }

    private async Task<TResult> ExecuteAsync<TResult>(Func<FindOptions<TEntity>, Task<TResult>> execute, Func<ExceptionError, TResult> failure,
        bool paged = false, bool first = false)
    {
        var options = first || this.modelPaging is not null ? this.CopyOptions() : this.options;
        if (this.modelPaging is { } paging && (paged || paging.PageSize > 0))
        {
            try
            {
                var window = FindOptionsBuilder.NormalizePaging(paging.Page, paging.PageSize);
                options.Skip ??= window.Skip;
                options.Take ??= window.PageSize;
            }
            catch (OverflowException ex)
            {
                return failure(new ExceptionError(ex));
            }
        }

        if (first)
        {
            options.Take = 1;
        }

        return await execute(options).AnyContext();
    }

    private FindOptions<TEntity> CopyOptions() => new()
    {
        Skip = this.options.Skip,
        Take = this.options.Take,
        NoTracking = this.options.NoTracking,
        Distinct = this.options.Distinct,
        Order = this.options.Order,
        Orders = this.options.Orders,
        Include = this.options.Include,
        Includes = this.options.Includes,
        Hierarchy = this.options.Hierarchy
    };
}
