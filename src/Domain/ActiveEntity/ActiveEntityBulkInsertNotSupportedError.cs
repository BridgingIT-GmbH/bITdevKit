// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain;

/// <summary>Indicates that the selected ActiveEntity context has no compatible native bulk inserter.</summary>
/// <example><code>var unsupported = result.HasError&lt;ActiveEntityBulkInsertNotSupportedError&gt;();</code></example>
public sealed class ActiveEntityBulkInsertNotSupportedError()
    : ResultErrorBase("Native bulk insert is not configured for the selected ActiveEntity provider and context.");
