// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

using BridgingIT.DevKit.Common;

/// <summary>Reads and writes the HTTP representation of a typed blob payload.</summary>
/// <remarks>Leave caller-owned streams open. Validate the entire input and enforce application-specific value limits.</remarks>
/// <example><code>services.AddBlobStorage(options => options.WithPayloadType&lt;MeasurementBatch, MeasurementCsvRepresentation&gt;("measurements"));</code></example>
public interface IBlobPayloadRepresentation<T>
{
    /// <summary>Gets the media type shared by uploads and downloads, without parameters.</summary>
    /// <example><code>public string MediaType =&gt; "text/csv";</code></example>
    string MediaType { get; }

    /// <summary>Reads the request representation from a bounded seekable stream. The charset is null when omitted.</summary>
    /// <example><code>var result = await representation.ReadAsync(input, "utf-8", cancellationToken);</code></example>
    ValueTask<Result<T>> ReadAsync(Stream source, string charset, CancellationToken cancellationToken);

    /// <summary>Writes the download representation to a bounded forward-only stream.</summary>
    /// <example><code>var result = await representation.WriteAsync(value, output, cancellationToken);</code></example>
    ValueTask<Result> WriteAsync(T value, Stream destination, CancellationToken cancellationToken);
}
