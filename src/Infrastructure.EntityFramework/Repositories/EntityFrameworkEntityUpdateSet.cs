// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;

using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

/// <summary>
/// EF Core–specific implementation of <see cref="IEntityUpdateSet{TEntity}"/>.
/// Collects property assignments in a type-safe way and translates them
/// into EF Core <c>ExecuteUpdateAsync</c> calls.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <remarks>
/// This class is internal to the EF Core active entity provider/repository and should not be used directly
/// by consumers. Instead, use the <c>UpdateAsync</c> methods on the provider,
/// which accept an <see cref="Action{T}"/> delegate over <see cref="IEntityUpdateSet{TEntity}"/> to configure updates.
/// </remarks>
/// <example>
/// Example usage through the active entity/repository provider:
/// <code>
/// var result = await repository.UpdateAsync(
///     new Specification&lt;User&gt;(u => u.LastLogin &lt; DateTime.UtcNow.AddYears(-1)),
///     set => set
///         .Set(u => u.IsActive, false)                 // constant
///         .Set(u => u.LoginCount, u => u.LoginCount+1) // computed
///         .Set(u => u.LastLogin, u => DateTime.UtcNow) // dynamic
/// );
///
/// if (result.IsSuccess)
/// {
///     Console.WriteLine($"Updated {result.Value} users");
/// }
/// </code>
/// </example>
public class EntityFrameworkEntityUpdateSet<TEntity> : IEntityUpdateSet<TEntity>
    where TEntity : class, IEntity
{
    /// <summary>
    /// Gets the list of property assignments collected by this update set.
    /// </summary>
    /// <remarks>
    /// In EF Core 10+, ExecuteUpdateAsync accepts an Action instead of Expression,
    /// making dynamic updates much simpler. We store the assignments and apply them
    /// in the ExecuteUpdateAsync lambda.
    /// </remarks>
    private readonly List<Assignment> assignments = [];

    /// <summary>
    /// Represents a single property assignment with its selector and value.
    /// </summary>
    public class Assignment
    {
        /// <summary>
        /// Gets or sets the property selector.
        /// </summary>
        public LambdaExpression PropertySelector { get; set; }

        /// <summary>
        /// Gets or sets the value.
        /// </summary>
        public object Value { get; set; }

        /// <summary>
        /// Gets or sets the value factory.
        /// </summary>
        public LambdaExpression ValueFactory { get; set; }

        /// <summary>
        /// Gets the is computed.
        /// </summary>
        public bool IsComputed => this.ValueFactory != null;
    }

    /// <summary>
    /// Gets the assignments.
    /// </summary>
    public IReadOnlyList<Assignment> Assignments => this.assignments;

    /// <summary>Checks whether the update set assigns the specified root property.</summary>
    /// <example><code>var changesId = updateSet.AssignsProperty(nameof(IEntity.Id));</code></example>
    public bool AssignsProperty(string name) =>
        this.assignments.Any(assignment => SelectsProperty(assignment.PropertySelector.Body, name));

    /// <summary>Resolves EF property names once so validation and SQL translation use the same property.</summary>
    internal void BindPropertyNames()
    {
        foreach (var assignment in this.assignments)
        {
            if (assignment.PropertySelector.Body is not MethodCallExpression
                {
                    Method: { DeclaringType: var type, Name: nameof(EF.Property) },
                    Arguments: [var entity, var name and not ConstantExpression]
                } property || type != typeof(EF))
            {
                continue;
            }

            var propertyName = Expression.Lambda<Func<string>>(name).Compile(preferInterpretation: true)();
            var boundSelector = property.Update(null, [entity, Expression.Constant(propertyName, typeof(string))]);
            assignment.PropertySelector = Expression.Lambda(boundSelector, assignment.PropertySelector.Parameters);
        }
    }

    /// <summary>
    /// Adds a property assignment to the update set with a constant value.
    /// </summary>
    /// <typeparam name="TProperty">The type of the property being updated.</typeparam>
    /// <param name="property">The property selector expression.</param>
    /// <param name="value">The constant value to assign to the property.</param>
    /// <returns>The current <see cref="IEntityUpdateSet{TEntity}"/> for chaining.</returns>
    /// <example>
    /// <code>
    /// set => set
    ///     .Set(u => u.IsActive, false)
    ///     .Set(u => u.Status, "Inactive")
    /// </code>
    /// </example>
    public IEntityUpdateSet<TEntity> Set<TProperty>(Expression<Func<TEntity, TProperty>> property, TProperty value)
    {
        this.assignments.Add(new Assignment
        {
            PropertySelector = property,
            Value = value,
            ValueFactory = null
        });

        return this;
    }

    /// <summary>
    /// Adds a property assignment to the update set with a computed value
    /// based on the entity itself.
    /// </summary>
    /// <typeparam name="TProperty">The type of the property being updated.</typeparam>
    /// <param name="property">The property selector expression.</param>
    /// <param name="valueFactory">An expression that computes the new value from the entity.</param>
    /// <returns>The current <see cref="IEntityUpdateSet{TEntity}"/> for chaining.</returns>
    /// <example>
    /// <code>
    /// set => set
    ///     .Set(u => u.LoginCount, u => u.LoginCount + 1)
    ///     .Set(u => u.LastLogin, u => DateTime.UtcNow)
    /// </code>
    /// </example>
    public IEntityUpdateSet<TEntity> Set<TProperty>(Expression<Func<TEntity, TProperty>> property, Expression<Func<TEntity, TProperty>> valueFactory)
    {
        this.assignments.Add(new Assignment
        {
            PropertySelector = property,
            Value = null,
            ValueFactory = valueFactory
        });

        return this;
    }

    /// <summary>
    /// Applies all collected assignments to the provided setters action.
    /// </summary>
    /// <param name="setters">The EF update setters.</param>
    /// <param name="providerManagedProperty">An optional root property that the provider assigns separately.</param>
    internal void ApplyTo(UpdateSettersBuilder<TEntity> setters, string providerManagedProperty = null)
    {
        foreach (var assignment in this.assignments)
        {
            if (providerManagedProperty is not null && SelectsProperty(assignment.PropertySelector.Body, providerManagedProperty))
            {
                continue;
            }

            if (assignment.IsComputed)
            {
#pragma warning disable EF1001
                setters.SetProperty(assignment.PropertySelector, assignment.ValueFactory);
#pragma warning restore EF1001
            }
            else
            {
#pragma warning disable EF1001
                setters.SetProperty(
                    assignment.PropertySelector,
                    Expression.Constant(assignment.Value, assignment.PropertySelector.ReturnType));
#pragma warning restore EF1001
            }
        }
    }

    private static bool SelectsProperty(Expression selector, string name) => selector switch
    {
        MemberExpression { Member.Name: var member, Expression: ParameterExpression or UnaryExpression { Operand: ParameterExpression } } =>
            member == name,
        MethodCallExpression
        {
            Method: { DeclaringType: var type, Name: nameof(EF.Property) },
            Arguments: [ParameterExpression or UnaryExpression { Operand: ParameterExpression }, ConstantExpression { Value: string property }]
        } => type == typeof(EF) && property == name,
        _ => false
    };
}
