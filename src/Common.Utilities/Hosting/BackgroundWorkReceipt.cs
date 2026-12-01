// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Identifies accepted work and exposes its typed result.</summary>
/// <typeparam name="TResult">The value returned by the operation.</typeparam>
/// <param name="RequestId">The process-local work ID used to inspect or cancel the invocation.</param>
/// <param name="Completion">The task that settles when the invocation reaches a terminal state.</param>
/// <example><code>var outcome = await receipt.Completion;</code></example>
public sealed record BackgroundWorkReceipt<TResult>(Guid RequestId, Task<Result<TResult>> Completion);
