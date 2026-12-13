// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

// The provider's synchronization boundary owns every registry call.
/// <summary>Tracks exact-run writer leases and replay fences.</summary>
/// <example><code>var registry = new ProfilingWriterRegistry(Guid.NewGuid(), 256);</code></example>
public sealed class ProfilingWriterRegistry(Guid epoch, int capacity, Action<Guid> released = null)
{
    private readonly Dictionary<Guid, Writer> writers = [];
    private readonly Dictionary<Guid, Guid> attempts = [];

    /// <summary>Gets the latest writer admission or clear boundary.</summary>
    /// <example><code>var generation = registry.Generation;</code></example>
    public long Generation { get; private set; }

    /// <summary>Gets the number of retained writer registrations, including registrations awaiting pruning.</summary>
    /// <example><code>var registrations = registry.Count;</code></example>
    public int Count => this.writers.Count;

    internal IReadOnlyList<ProfilingWriterRegistrationState> Snapshot() => Array.AsReadOnly(this.writers.Values.Select(writer =>
        new ProfilingWriterRegistrationState(writer.AttemptId, writer.Lease, writer.Retired)).ToArray());

    internal void Restore(long generation, IReadOnlyList<ProfilingWriterRegistrationState> registrations)
    {
        if (generation < 0 || registrations is null || registrations.Count > capacity || this.writers.Count != 0)
        {
            throw new ArgumentException("A bounded original writer registry snapshot is required.");
        }

        var identities = new HashSet<Guid>();
        var attempts = new HashSet<Guid>();
        var tokens = new HashSet<Guid>();
        foreach (var registration in registrations)
        {
            var lease = registration?.Lease;
            if (registration is null || registration.AttemptId == Guid.Empty || lease is null || lease.WriterId == Guid.Empty || lease.Token == Guid.Empty || lease.StoreEpoch != epoch
                || lease.Generation <= 0 || lease.Generation > generation || lease.RunId == Guid.Empty || lease.ExpiresUtc.Offset != TimeSpan.Zero || lease.SettledThrough < 0
                || !identities.Add(lease.WriterId) || !attempts.Add(registration.AttemptId) || !tokens.Add(lease.Token))
            {
                throw new ArgumentException("An original writer registration contains invalid persistent state.");
            }

        }

        foreach (var registration in registrations)
        {
            var lease = registration.Lease;
            this.writers.Add(lease.WriterId, new Writer(registration.AttemptId, lease) { Retired = registration.Retired });
            this.attempts.Add(registration.AttemptId, lease.WriterId);
        }

        this.Generation = generation;
    }

    /// <summary>Admits a bounded writer lease or returns the still-active lease for the same attempt and process run.</summary>
    /// <example><code>var result = registry.Open(request, utcNow, TimeSpan.FromMinutes(1));</code></example>
    public Result<ProfilingWriterLease> Open(ProfilingOpenWriterRequest request, DateTimeOffset utc, TimeSpan maximumDuration)
    {
        if (request is null || request.AttemptId == Guid.Empty || request.Node is null || request.Node.Identity.Id == Guid.Empty)
        {
            return Result<ProfilingWriterLease>.Failure(new ProfilingValidationError("A stable attempt ID and cached node identity are required."));
        }

        if (request.LeaseDuration <= TimeSpan.Zero || request.LeaseDuration > maximumDuration || request.Node.ProcessStartedUtc.Offset != TimeSpan.Zero)
        {
            return Result<ProfilingWriterLease>.Failure(new ProfilingValidationError("A bounded lease duration and UTC node descriptor are required."));
        }

        if (this.attempts.TryGetValue(request.AttemptId, out var known) && this.writers.TryGetValue(known, out var previous))
        {
            return previous.Lease.RunId == request.Node.Identity.Id && previous.Lease.ExpiresUtc > utc && !previous.Retired
                ? Result<ProfilingWriterLease>.Success(previous.Lease)
                : Result<ProfilingWriterLease>.Failure(new ProfilingUnavailableError("The original writer attempt is no longer active."));
        }

        this.Prune(utc);
        if (this.writers.Count >= capacity)
        {
            return Result<ProfilingWriterLease>.Failure(new ProfilingBusyError("The profiling writer registry is at capacity."));
        }

        var lease = new ProfilingWriterLease
        {
            WriterId = Guid.NewGuid(), Token = Guid.NewGuid(), StoreEpoch = epoch, Generation = checked(++this.Generation),
            RunId = request.Node.Identity.Id, ExpiresUtc = utc.Add(request.LeaseDuration),
        };

        this.writers.Add(lease.WriterId, new Writer(request.AttemptId, lease));
        this.attempts.Add(request.AttemptId, lease.WriterId);
        return Result<ProfilingWriterLease>.Success(lease);
    }

    /// <summary>Returns the active registration matching the original store, token, generation, and exact process run.</summary>
    /// <example><code>var writer = registry.Find(lease, utcNow);</code></example>
    public Writer Find(ProfilingWriterLease lease, DateTimeOffset utc)
    {
        if (lease is null || lease.StoreEpoch != epoch || !this.writers.TryGetValue(lease.WriterId, out var writer)
            || writer.Retired || writer.Lease.ExpiresUtc <= utc || writer.Lease.Token != lease.Token
            || writer.Lease.Generation != lease.Generation || writer.Lease.RunId != lease.RunId)
        {
            return null;
        }

        return writer;
    }

    /// <summary>Renews an active writer and advances its settled sequence while reporting pending clear requests.</summary>
    /// <example><code>var result = registry.Synchronize(request, utcNow, pendingClears);</code></example>
    public ProfilingWriterSynchronizationResult Synchronize(ProfilingWriterSynchronizationRequest request, DateTimeOffset utc,
        IReadOnlyList<ProfilingPendingClear> pending)
    {
        var writer = this.Find(request.Lease, utc);
        if (writer is null)
        {
            return new() { Active = false, Lease = request.Lease };
        }

        writer.Lease = writer.Lease with
        {
            SettledThrough = Math.Max(writer.Lease.SettledThrough, request.SettledThrough),
            ExpiresUtc = utc.Add(request.LeaseDuration),
        };

        return new() { Active = true, Lease = writer.Lease, PendingClears = pending };
    }

    /// <summary>Advances the admission boundary and snapshots the active writers eligible for a clear.</summary>
    /// <example><code>var boundary = registry.Prepare(utcNow);</code></example>
    public (long Generation, IReadOnlyList<ProfilingWriterLease> Leases) Prepare(DateTimeOffset utc)
    {
        var boundary = this.Generation;
        this.Generation = checked(this.Generation + 1);
        return (boundary, Array.AsReadOnly(this.writers.Values.Where(w => !w.Retired && w.Lease.ExpiresUtc > utc).Select(w => w.Lease).ToArray()));
    }

    /// <summary>Retires an active writer that matches the original lease.</summary>
    /// <example><code>registry.Close(lease, utcNow);</code></example>
    public void Close(ProfilingWriterLease lease, DateTimeOffset utc)
    {
        var writer = this.Find(lease, utc);
        if (writer is not null)
        {
            writer.Retired = true;
        }
    }

    /// <summary>Reports whether an active writer's completion sequence is newer than its settled watermark.</summary>
    /// <example><code>var admissible = registry.ReplayProtected(envelope, utcNow);</code></example>
    public bool ReplayProtected(ProfilingWriteEnvelope envelope, DateTimeOffset utc) =>
        this.Find(envelope.Lease, utc) is { } writer && envelope.CompletionSequence > writer.Lease.SettledThrough;

    /// <summary>Reports whether a live writer still references this exact process run.</summary>
    /// <example><code>var referenced = registry.ReferencesNode(runId, utcNow);</code></example>
    public bool ReferencesNode(Guid id, DateTimeOffset utc) => this.writers.Values.Any(writer => !writer.Retired && writer.Lease.ExpiresUtc > utc && writer.Lease.RunId == id);

    /// <summary>Removes retired or expired registrations and releases their exact process-run references.</summary>
    /// <example><code>registry.Prune(utcNow);</code></example>
    public void Prune(DateTimeOffset utc)
    {
        foreach (var writer in this.writers.Values.Where(w => w.Retired || w.Lease.ExpiresUtc <= utc).ToArray())
        {
            this.writers.Remove(writer.Lease.WriterId);
            this.attempts.Remove(writer.AttemptId);
            released?.Invoke(writer.Lease.RunId);
        }
    }

    /// <summary>Retains the admission attempt and mutable lease state for one exact process-run writer.</summary>
    /// <param name="attemptId">The stable attempt identifier used to deduplicate writer admission.</param>
    /// <param name="lease">The original lease, including its exact run and settled completion watermark.</param>
    /// <example><code>var writer = registry.Find(lease, utcNow);</code></example>
    public sealed class Writer(Guid attemptId, ProfilingWriterLease lease)
    {
        /// <summary>Gets the stable attempt identifier used to deduplicate writer admission.</summary>
        /// <example><code>var attempt = writer.AttemptId;</code></example>
        public Guid AttemptId { get; } = attemptId;

        /// <summary>Gets or sets the original admission authority with its latest renewal and settled watermark.</summary>
        /// <example><code>var expiresUtc = writer.Lease.ExpiresUtc;</code></example>
        public ProfilingWriterLease Lease { get; set; } = lease;

        /// <summary>Gets or sets whether the writer has closed and can no longer admit records.</summary>
        /// <example><code>var closed = writer.Retired;</code></example>
        public bool Retired { get; set; }
    }
}

/// <summary>Retains a writer admission, its lease, and retirement state.</summary>
/// <param name="AttemptId">The deduplicated writer admission attempt.</param>
/// <param name="Lease">The exact process-run lease and settled watermark.</param>
/// <param name="Retired">Whether the registration has closed.</param>
/// <example><code>services.AddProfiling(options => options.WithOperationProfiling());</code></example>
public sealed record ProfilingWriterRegistrationState(Guid AttemptId, ProfilingWriterLease Lease, bool Retired);
