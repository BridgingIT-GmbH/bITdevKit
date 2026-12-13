// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web;

/// <summary>Pairs one admitted HTTP request with its own concurrency reservation and collection epoch.</summary>
/// <example><code>var admission = tracker.BeginRequest(); tracker.CompleteRequest("GET", "/orders", 200, 15, DateTimeOffset.UtcNow, admission);</code></example>
public sealed class AspNetRequestAdmission
{
    private readonly AspNetMetricsTracker owner;
    private int completed;

    internal AspNetRequestAdmission(AspNetMetricsTracker owner, bool accepted, long collectionVersion)
    {
        this.owner = owner;
        this.Accepted = accepted;
        this.CollectionVersion = collectionVersion;
    }

    /// <summary>Gets the reusable receipt for requests that collection did not admit.</summary>
    /// <example><code>var rejected = AspNetRequestAdmission.Rejected;</code></example>
    public static AspNetRequestAdmission Rejected { get; } = new(null, false, 0);

    /// <summary>Gets whether this request owns an active-request reservation.</summary>
    /// <example><code>if (!admission.Accepted) return;</code></example>
    public bool Accepted { get; }

    /// <summary>Gets the collection epoch that admitted the request.</summary>
    /// <example><code>var version = admission.CollectionVersion;</code></example>
    public long CollectionVersion { get; }

    /// <summary>Consumes the matching tracker's reservation once without affecting another request.</summary>
    /// <example><code>var firstCompletion = admission.TryComplete(tracker);</code></example>
    internal bool TryComplete(AspNetMetricsTracker tracker) => this.Accepted && ReferenceEquals(this.owner, tracker) && Interlocked.Exchange(ref this.completed, 1) == 0;
}
