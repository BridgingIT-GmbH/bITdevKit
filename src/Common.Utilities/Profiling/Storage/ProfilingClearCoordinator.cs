// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

// All state transitions share the provider's append/runtime synchronization boundary.
/// <summary>Coordinates bounded profiling clear fences and writer acknowledgements.</summary>
/// <example><code>services.AddProfiling(options => options.WithOperationProfiling());</code></example>
public sealed class ProfilingClearCoordinator(ProfilingStorageOptions options, string scope, Func<OperationProfilingQuery, OperationProfilingQuery> normalizeOperationSelection)
{
    private readonly List<Clear> clears = [];

    /// <summary>Gets the clear currently preparing writer cutoffs or applying its sealed fence.</summary>
    /// <example><code>var active = coordinator.Current;</code></example>
    public Clear Current => this.clears.FirstOrDefault(c => c.State is ProfilingClearState.Preparing or ProfilingClearState.Applying);

    /// <summary>Gets the bounded retained clear fences and their lifecycle state.</summary>
    /// <example><code>var fences = coordinator.Clears;</code></example>
    public IReadOnlyList<Clear> Clears => this.clears;

    internal void Restore(IReadOnlyList<Clear> stored)
    {
        if (stored is null || stored.Count > options.MaximumClearFences || this.clears.Count != 0
            || stored.Any(clear => clear is null) || stored.Count(clear => clear.State is ProfilingClearState.Preparing or ProfilingClearState.Applying) > 1
            || stored.Select(clear => clear.Id).Distinct().Count() != stored.Count)
        {
            throw new ArgumentException("A bounded serialized clear coordination snapshot is required.");
        }

        foreach (var clear in stored)
        {
            if (clear is null || clear.Id == Guid.Empty || Validate(clear.Selection) is not null || !Enum.IsDefined(clear.State)
                || clear.Eligible.Count > options.MaximumWriterLeases || clear.Cutoffs.Count > clear.Eligible.Count
                || clear.PreparedUtc.Offset != TimeSpan.Zero || clear.DeadlineUtc.Offset != TimeSpan.Zero || clear.DeadlineUtc <= clear.PreparedUtc
                || clear.Generation < 0 || clear.Cutoffs.Any(cutoff => cutoff.Value < 0 || !clear.Eligible.ContainsKey(cutoff.Key)))
            {
                throw new ArgumentException("A persisted clear contains invalid eligibility or lifecycle state.");
            }

        }

        this.clears.AddRange(stored);
    }

    /// <summary>Validates a clear selection and snapshots eligible writers before accepting completion cutoffs.</summary>
    /// <example><code>var prepared = coordinator.Prepare(request, registry, utcNow, runtimeActive: false);</code></example>
    public Result<Clear> Prepare(ProfilingClearRequest request, ProfilingWriterRegistry writers, DateTimeOffset utc, bool runtimeActive)
    {
        var error = Validate(request);
        if (error is not null)
        {
            return Result<Clear>.Failure(error);
        }

        try
        {
            if (request.OperationSelection is { } selection)
            {
                request = request with { OperationSelection = normalizeOperationSelection(selection with
                {
                    Cursor = null, Boundary = null, PageSize = 1, MaximumAnalysisCount = 1, View = OperationProfilingView.Recent,
                }) };

                if (System.Text.Json.JsonSerializer.Serialize(request.OperationSelection).Length > 65536)
                {
                    throw new ArgumentException("The operation selection exceeds its persistence bound.");
                }
            }
        }
        catch (ArgumentException)
        {
            return Result<Clear>.Failure(new ProfilingValidationError("Group deletion requires a bounded, valid exact operation selection."));
        }

        this.Prune(writers, utc);
        if (this.Current is not null || this.clears.Count >= options.MaximumClearFences)
        {
            return Result<Clear>.Failure(new ProfilingBusyError("Profiling clear coordination is at capacity or another clear is active."));
        }

        if (request.DataSet != ProfilingDataSet.Operations && runtimeActive)
        {
            return Result<Clear>.Failure(new ProfilingBusyError("An active Runtime session must end before clearing Runtime history."));
        }

        var boundary = request.DataSet == ProfilingDataSet.Runtime ? (0L, (IReadOnlyList<ProfilingWriterLease>)Array.Empty<ProfilingWriterLease>()) : writers.Prepare(utc);
        var clear = new Clear(Guid.NewGuid(), request with { }, utc, utc.Add(options.ClearPreparationTimeout), boundary.Item1, boundary.Item2);
        this.clears.Add(clear);
        return Result<Clear>.Success(clear);
    }

    /// <summary>Returns unexpired preparing clears that captured this writer in their eligible target set.</summary>
    /// <example><code>var pending = coordinator.Pending(lease, utcNow);</code></example>
    public IReadOnlyList<ProfilingPendingClear> Pending(ProfilingWriterLease lease, DateTimeOffset utc) => Array.AsReadOnly(
        this.clears.Where(c => c.State == ProfilingClearState.Preparing && c.DeadlineUtc > utc && c.Eligible.ContainsKey(lease.WriterId))
            .Select(c => new ProfilingPendingClear { Id = c.Id, Selection = c.Selection, PreparedUtc = c.PreparedUtc, DeadlineUtc = c.DeadlineUtc }).ToArray());

    /// <summary>Records one immutable completion cutoff for an eligible active writer, preserving it on retries.</summary>
    /// <example><code>var acknowledged = coordinator.Acknowledge(request, registry, utcNow);</code></example>
    public Result<ProfilingClearAcknowledgement> Acknowledge(ProfilingClearAcknowledgement request, ProfilingWriterRegistry writers, DateTimeOffset utc)
    {
        if (request?.Lease is null || request.CompletionCutoff < 0)
        {
            return Result<ProfilingClearAcknowledgement>.Failure(new ProfilingValidationError("An original lease and nonnegative clear cutoff are required."));
        }

        var clear = this.clears.SingleOrDefault(c => c.Id == request.ClearId);
        if (clear is null || !clear.Eligible.TryGetValue(request.Lease.WriterId, out var eligible) || eligible.Token != request.Lease.Token
            || eligible.StoreEpoch != request.Lease.StoreEpoch || eligible.Generation != request.Lease.Generation || eligible.RunId != request.Lease.RunId)
        {
            return Result<ProfilingClearAcknowledgement>.Failure(new ProfilingInvalidStateError("The writer is not eligible for this clear."));
        }

        if (clear.Cutoffs.TryGetValue(request.Lease.WriterId, out var original))
        {
            return Result<ProfilingClearAcknowledgement>.Success(request with { CompletionCutoff = original });
        }

        if (clear.State != ProfilingClearState.Preparing || clear.DeadlineUtc <= utc || writers.Find(request.Lease, utc) is null)
        {
            return Result<ProfilingClearAcknowledgement>.Failure(new ProfilingInvalidStateError("The clear preparation or writer has expired."));
        }

        clear.Cutoffs.Add(request.Lease.WriterId, request.CompletionCutoff);
        clear.Pulse();
        return Result<ProfilingClearAcknowledgement>.Success(request with { });
    }

    /// <summary>Reports whether every eligible writer has acknowledged or expired before the preparation deadline.</summary>
    /// <example><code>var ready = coordinator.CanSeal(clear, registry, utcNow);</code></example>
    public bool CanSeal(Clear clear, ProfilingWriterRegistry writers, DateTimeOffset utc) =>
        clear.State == ProfilingClearState.Preparing && clear.DeadlineUtc > utc
        && clear.Eligible.Values.All(lease => clear.Cutoffs.ContainsKey(lease.WriterId) || writers.Find(lease, utc) is null);

    /// <summary>Moves a prepared clear into application and wakes callers waiting for its lifecycle to change.</summary>
    /// <example><code>if (coordinator.CanSeal(clear, registry, utcNow)) coordinator.Seal(clear, utcNow);</code></example>
    public void Seal(Clear clear, DateTimeOffset utc)
    {
        clear.State = ProfilingClearState.Applying;
        clear.SealedUtc = utc;
        clear.Pulse();
    }

    /// <summary>Reports whether a sealed clear excludes the operation's generation, selection, and completion sequence.</summary>
    /// <example><code>var rejected = coordinator.Fenced(envelope);</code></example>
    public bool Fenced(ProfilingWriteEnvelope envelope) => this.clears.Any(c => c.SealedUtc is not null && c.Matches(envelope));

    /// <summary>Removes failed unsealed clears and completed fences whose eligible writers no longer need replay protection.</summary>
    /// <example><code>coordinator.Prune(registry, utcNow);</code></example>
    public void Prune(ProfilingWriterRegistry writers, DateTimeOffset utc)
    {
        this.clears.RemoveAll(c => c.State == ProfilingClearState.Failed && c.SealedUtc is null
            || c.State == ProfilingClearState.Completed && c.Eligible.Values.All(lease =>
                writers.Find(lease, utc) is not { } writer || !c.Cutoffs.TryGetValue(lease.WriterId, out var cutoff) || writer.Lease.SettledThrough >= cutoff));
    }

    /// <summary>Projects the clear's timestamps, deletion counts, provider scope, and remaining work.</summary>
    /// <example><code>var result = coordinator.Result(clear);</code></example>
    public ProfilingClearResult Result(Clear clear) => new(clear.RemovedRuntimeSessions, clear.RemovedSnapshots)
    {
        ClearId = clear.Id, DataSet = clear.Selection.DataSet, FromUtc = clear.Selection.FromUtc, ToUtc = clear.Selection.ToUtc,
        PreparedUtc = clear.PreparedUtc, SealedUtc = clear.SealedUtc, CompletedUtc = clear.CompletedUtc, ProviderScope = scope,
        State = clear.State, RemovedOperationCount = clear.RemovedOperations, RemovedSegmentSummaryCount = clear.RemovedSummaries,
        HasRemainingWork = clear.State is ProfilingClearState.Preparing or ProfilingClearState.Applying,
    };

    /// <summary>Validates dataset, UTC time bounds, and the exact operation selection allowed for group deletion.</summary>
    /// <example><code>var error = ProfilingClearCoordinator.Validate(request);</code></example>
    public static IResultError Validate(ProfilingClearRequest request) => request is null || !Enum.IsDefined(request.DataSet)
        || request.FromUtc.HasValue != request.ToUtc.HasValue || request.FromUtc?.Offset != null && request.FromUtc.Value.Offset != TimeSpan.Zero
        || request.ToUtc?.Offset != null && request.ToUtc.Value.Offset != TimeSpan.Zero || request.FromUtc >= request.ToUtc
        || request.OperationSelection is { } selection && (request.DataSet != ProfilingDataSet.Operations || request.FromUtc.HasValue
            || selection.Key is null || selection.Kind is null || selection.KeyContains is not null || selection.Cursor is not null || selection.Boundary is not null || selection.AfterCommitWatermark.HasValue
            || !selection.FromUtc.HasValue || !selection.ToUtc.HasValue || selection.FromUtc.Value.Offset != TimeSpan.Zero || selection.ToUtc.Value.Offset != TimeSpan.Zero
            || selection.FromUtc >= selection.ToUtc)
        ? new ProfilingValidationError("Clear selection requires a valid dataset and UTC range. Group deletion additionally requires Operations, an exact key and kind, and an explicit UTC selection without paging.") : null;

    /// <summary>Retains one clear's fixed writer targets, acknowledged cutoffs, and deletion progress.</summary>
    /// <param name="id">The unique clear identifier used by acknowledgements.</param>
    /// <param name="selection">The fixed dataset and optional time or exact operation selection.</param>
    /// <param name="preparedUtc">The UTC time when preparation began.</param>
    /// <param name="deadlineUtc">The UTC deadline for eligible writer acknowledgements.</param>
    /// <param name="generation">The last writer admission generation included in this clear.</param>
    /// <param name="eligible">The leases of the writers captured at preparation, with distinct writer identifiers.</param>
    /// <example><code>var clear = coordinator.Current;</code></example>
    public sealed class Clear(Guid id, ProfilingClearRequest selection, DateTimeOffset preparedUtc, DateTimeOffset deadlineUtc,
        long generation, IReadOnlyList<ProfilingWriterLease> eligible)
    {
        private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Gets the unique clear identifier used by acknowledgements.</summary>
        /// <example><code>var clearId = clear.Id;</code></example>
        public Guid Id { get; } = id;

        /// <summary>Gets the fixed dataset and optional time or exact operation selection.</summary>
        /// <example><code>var dataset = clear.Selection.DataSet;</code></example>
        public ProfilingClearRequest Selection { get; } = selection;

        /// <summary>Gets the UTC time when writer cutoff preparation began.</summary>
        /// <example><code>var preparedAt = clear.PreparedUtc;</code></example>
        public DateTimeOffset PreparedUtc { get; } = preparedUtc;

        /// <summary>Gets the UTC deadline for eligible writer acknowledgements.</summary>
        /// <example><code>var deadline = clear.DeadlineUtc;</code></example>
        public DateTimeOffset DeadlineUtc { get; } = deadlineUtc;

        /// <summary>Gets the last writer admission generation included in this clear.</summary>
        /// <example><code>var boundary = clear.Generation;</code></example>
        public long Generation { get; } = generation;

        /// <summary>Gets the immutable set of writer leases captured at preparation.</summary>
        /// <example><code>var targets = clear.Eligible.Values;</code></example>
        public IReadOnlyDictionary<Guid, ProfilingWriterLease> Eligible { get; } = eligible.ToDictionary(l => l.WriterId);

        /// <summary>Gets each acknowledged writer's final completion sequence included in the clear.</summary>
        /// <example><code>var acknowledgedWriters = clear.Cutoffs.Count;</code></example>
        public Dictionary<Guid, long> Cutoffs { get; } = [];

        /// <summary>Gets or sets the clear preparation, application, or terminal state.</summary>
        /// <example><code>var state = clear.State;</code></example>
        public ProfilingClearState State { get; set; } = ProfilingClearState.Preparing;

        /// <summary>Gets or sets the UTC time when the clear's write exclusion fence was sealed.</summary>
        /// <example><code>var sealedAt = clear.SealedUtc;</code></example>
        public DateTimeOffset? SealedUtc { get; set; }

        /// <summary>Gets or sets the UTC time when deletion completed.</summary>
        /// <example><code>var completedAt = clear.CompletedUtc;</code></example>
        public DateTimeOffset? CompletedUtc { get; set; }

        /// <summary>Gets or sets the number of removed operation records.</summary>
        /// <example><code>var operations = clear.RemovedOperations;</code></example>
        public long RemovedOperations { get; set; }

        /// <summary>Gets or sets the number of removed segment summaries.</summary>
        /// <example><code>var summaries = clear.RemovedSummaries;</code></example>
        public long RemovedSummaries { get; set; }

        /// <summary>Gets or sets the number of removed runtime sessions.</summary>
        /// <example><code>var sessions = clear.RemovedRuntimeSessions;</code></example>
        public int RemovedRuntimeSessions { get; set; }

        /// <summary>Gets or sets the number of removed runtime snapshots.</summary>
        /// <example><code>var snapshots = clear.RemovedSnapshots;</code></example>
        public long RemovedSnapshots { get; set; }

        /// <summary>Gets a task completed by the next acknowledged cutoff or lifecycle transition.</summary>
        /// <example><code>await clear.Changed;</code></example>
        public Task Changed => this.changed.Task;

        /// <summary>Completes the current change notification and prepares a fresh task for later transitions.</summary>
        /// <example><code>clear.Pulse();</code></example>
        public void Pulse()
        {
            var previous = this.changed;
            this.changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previous.TrySetResult();
        }

        /// <summary>Matches an operation against this clear's dataset, writer generation, time range, and acknowledged cutoff.</summary>
        /// <example><code>var included = clear.Matches(envelope);</code></example>
        public bool Matches(ProfilingWriteEnvelope envelope) => this.Selection.DataSet != ProfilingDataSet.Runtime
            && envelope.Lease.Generation <= this.Generation && InRange(this.Selection, envelope.Record.CompletedUtc)
            && (this.Selection.OperationSelection is null || OperationProfilingQueryMatcher.Matches(envelope.Record, this.Selection.OperationSelection))
            && (!this.Cutoffs.TryGetValue(envelope.Lease.WriterId, out var cutoff) || envelope.CompletionSequence <= cutoff);
    }

    /// <summary>Tests the selection's inclusive start and exclusive end, or accepts an unbounded selection.</summary>
    /// <example><code>var selected = ProfilingClearCoordinator.InRange(request, completedUtc);</code></example>
    public static bool InRange(ProfilingClearRequest request, DateTimeOffset utc) =>
        !request.FromUtc.HasValue || utc >= request.FromUtc.Value && utc < request.ToUtc.Value;
}
