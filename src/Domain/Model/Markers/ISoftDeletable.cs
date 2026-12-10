// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Model;

/// <summary>
/// Represents an entity with a standalone deletion flag, without requiring audit metadata.
/// </summary>
/// <remarks>
/// Register the repository or ActiveEntity soft-delete behavior to retain deleted entities.
/// Audited models normally use <see cref="IAuditable"/> and its audit behavior instead.
/// </remarks>
/// <example><code>entity.SetDeleted(false);</code></example>
public interface ISoftDeletable
{
    /// <summary>
    ///     Represents the soft delete state of an entity.
    ///     True indicates the entity is soft deleted, while False or Null indicates the entity is not soft deleted.
    /// </summary>
    /// <example><code>var retained = entity.Deleted == true;</code></example>
    bool? Deleted { get; }

    /// <summary>
    ///     Sets the 'Deleted' flag of an entity that implements ISoftDeletable.
    /// </summary>
    /// <example><code>entity.SetDeleted();</code></example>
    void SetDeleted(bool value = true);
}
