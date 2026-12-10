// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Model;

/// <summary>
/// Represents an entity whose audit state tracks creation, updates, deactivation, and deletion.
/// </summary>
/// <remarks>
/// The corresponding audit behavior controls persistence and optional soft deletion. Audited soft
/// deletion uses <see cref="AuditState.Deleted"/> directly and does not require <see cref="ISoftDeletable"/>.
/// Repository audit behavior enables retention by default; ActiveEntity audit behavior requires explicit opt-in.
/// </remarks>
/// <example><code>entity.AuditState.SetUndeleted();</code></example>
public interface IAuditable
{
    /// <summary>
    ///     Represents the state of an audit for an entity, including creation, update, deactivation, and deletion details.
    ///     Provides properties to track who made changes, when changes were made, and descriptions/reasons for changes.
    ///     Exposes methods to determine the current state of the entity (created, updated, deactivated, or deleted).
    /// </summary>
    /// <example><code>var creator = entity.AuditState.CreatedBy;</code></example>
    AuditState AuditState { get; set; }
}
