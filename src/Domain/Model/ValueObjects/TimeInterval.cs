// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Model;

using System.Globalization;
using System.Text.Json.Serialization;

/// <summary>Represents a nonempty interval of instants with an inclusive start and exclusive end.</summary>
/// <remarks>Endpoints are normalized to UTC. Adjacent intervals do not overlap.</remarks>
/// <example><code>var slot = TimeInterval.Create(start, start.AddHours(2));</code></example>
[JsonFactory(nameof(Start), nameof(End))]
public sealed class TimeInterval : ValueObject
{
    private TimeInterval(DateTimeOffset start, DateTimeOffset end) => (this.Start, this.End) = (start, end);

    /// <summary>Gets the included start instant in UTC.</summary>
    /// <example><code>var start = slot.Start;</code></example>
    public DateTimeOffset Start { get; }

    /// <summary>Gets the excluded end instant in UTC.</summary>
    /// <example><code>var end = slot.End;</code></example>
    public DateTimeOffset End { get; }

    /// <summary>Gets the elapsed duration between the endpoints.</summary>
    /// <example><code>var hours = slot.Duration.TotalHours;</code></example>
    [JsonIgnore]
    public TimeSpan Duration => this.End - this.Start;

    /// <summary>Creates an interval whose end is strictly after its start.</summary>
    /// <example><code>var slot = TimeInterval.Create(start, start.AddHours(2));</code></example>
    public static Result<TimeInterval> Create(DateTimeOffset start, DateTimeOffset end) => end <= start
        ? Result<TimeInterval>.Failure("The interval end must be after its start.")
        : Result<TimeInterval>.Success(new TimeInterval(start.ToUniversalTime(), end.ToUniversalTime()));

    /// <summary>Checks whether an instant is at or after the start and before the end.</summary>
    /// <example><code>var withinSlot = slot.Contains(now);</code></example>
    public bool Contains(DateTimeOffset instant) => this.Start <= instant && instant < this.End;

    /// <summary>Checks whether another interval shares a positive duration with this interval.</summary>
    /// <example><code>var conflict = first.Overlaps(second);</code></example>
    public bool Overlaps(TimeInterval other) => other is not null && this.Start < other.End && other.Start < this.End;

    /// <summary>Checks whether the intervals meet at an endpoint without overlapping.</summary>
    /// <example><code>var consecutive = first.IsAdjacentTo(second);</code></example>
    public bool IsAdjacentTo(TimeInterval other) => other is not null && (this.End == other.Start || other.End == this.Start);

    /// <summary>Returns the shared interval, or fails when the intervals have no positive-duration intersection.</summary>
    /// <example><code>var shared = first.Intersection(second);</code></example>
    public Result<TimeInterval> Intersection(TimeInterval other) => other is null
        ? Result<TimeInterval>.Failure("Supply the other interval.")
        : Create(this.Start > other.Start ? this.Start : other.Start, this.End < other.End ? this.End : other.End);

    /// <summary>Combines the ordered UTC endpoints into a hash code.</summary>
    /// <example><code>var unique = intervals.ToHashSet();</code></example>
    public override int GetHashCode() => HashCode.Combine(this.Start, this.End);

    /// <summary>Returns the UTC endpoints using inclusive-start and exclusive-end notation.</summary>
    /// <example><code>var text = slot.ToString();</code></example>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"[{this.Start:O}, {this.End:O})");

    /// <inheritdoc/>
    protected override IEnumerable<object> GetAtomicValues() => [this.Start, this.End];
}
