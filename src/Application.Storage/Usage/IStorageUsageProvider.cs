// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Supplies provider-owned read-only catalog observations and bounded metadata samples.</summary>
/// <example><code>var result = await provider.CaptureAsync(options, token);</code></example>
public interface IStorageUsageProvider
{
    /// <summary>Describes the physical source without collecting item content.</summary>
    /// <example><code>var source = await provider.DescribeAsync(token);</code></example>
    Task<Result<StorageUsageProviderDescriptor>> DescribeAsync(CancellationToken cancellationToken = default);

    /// <summary>Collects within the supplied limits, retaining catalog observations when sampling fails.</summary>
    /// <example><code>var capture = await provider.CaptureAsync(options, token);</code></example>
    Task<Result<StorageUsageCapture>> CaptureAsync(StorageUsageCollectionOptions options, CancellationToken cancellationToken = default);
}

/// <summary>Reports a safe collection failure code without exposing backend connection details.</summary>
/// <param name="reasonCode">The bounded operational reason.</param>
/// <example><code>return Result&lt;StorageUsageCapture&gt;.Failure(new StorageUsageCollectionError("Timeout"));</code></example>
public sealed class StorageUsageCollectionError(string reasonCode) : ResultErrorBase("Storage usage collection is unavailable.")
{
    /// <summary>Gets the safe reason code.</summary>
    /// <example><code>var reason = error.ReasonCode;</code></example>
    public string ReasonCode { get; } = reasonCode;
}
