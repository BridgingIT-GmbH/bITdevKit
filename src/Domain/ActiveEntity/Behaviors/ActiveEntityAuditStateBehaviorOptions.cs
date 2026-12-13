// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain;

/// <summary>
/// Configures ActiveEntity auditing and optional retention of deleted entities.
/// </summary>
/// <example><code>var options = new ActiveEntityAuditStateBehaviorOptions().EnableSoftDelete().AuditUser("operator");</code></example>
public class ActiveEntityAuditStateBehaviorOptions
{
    /// <summary>
    /// Gets or sets whether deletion retains the entity through its audit state. Defaults to false.
    /// </summary>
    /// <example><code>options.SoftDeleteEnabled = true;</code></example>
    public bool SoftDeleteEnabled { get; set; }

    /// <summary>
    /// Enables or disables audited soft deletion and returns these options.
    /// </summary>
    /// <example><code>options.EnableSoftDelete();</code></example>
    public ActiveEntityAuditStateBehaviorOptions EnableSoftDelete(bool value = true)
    {
        this.SoftDeleteEnabled = value;
        return this;
    }

    /// <summary>
    /// Gets or sets the identity used for audit fields (e.g., CreatedBy, UpdatedBy).
    /// </summary>
    /// <example>
    /// <code>
    /// var options = new ActiveEntityAuditStateBehaviorOptions
    /// {
    ///     SoftDeleteEnabled = true,
    ///     AuditUserIdentity = "system-user"
    /// };
    /// </code>
    /// </example>
    public string AuditUserIdentity { get; set; } = "system";

    /// <summary>
    /// Sets the audit actor and returns these options.
    /// </summary>
    /// <example><code>options.AuditUser("operator");</code></example>
    public ActiveEntityAuditStateBehaviorOptions AuditUser(string value)
    {
        this.AuditUserIdentity = value;
        return this;
    }
}
