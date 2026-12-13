// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

/// <summary>
/// Carries the ambient measured segment through asynchronous application execution.
/// </summary>
/// <remarks>
/// Application code normally receives this behavior through
/// <see cref="IRuntimeProfilingMeasurementService"/> and does not manipulate the context directly.
/// </remarks>
/// <example><code>var segmentKey = context.Current?.SessionKey;</code></example>
public sealed class RuntimeProfilingSegmentContext
{
    private readonly AsyncLocal<Frame> current = new();

    /// <summary>Gets the active ambient segment, when one exists.</summary>
    /// <example><code>var segment = context.Current;</code></example>
    public RuntimeProfilingAmbientSegment Current
    {
        get
        {
            var frame = this.current.Value;
            while (frame is not null)
            {
                if (frame.IsActive && frame.Segment is not null)
                {
                    return frame.Segment;
                }

                frame = frame.Parent;
            }

            return null;
        }
    }

    internal Frame PushPending()
    {
        var frame = new Frame(this.current.Value);
        this.current.Value = frame;
        return frame;
    }

    internal sealed class Frame(Frame parent)
    {
        private int active = 1;
        private RuntimeProfilingAmbientSegment segment;

        public Frame Parent { get; } = parent;

        public bool IsActive => Volatile.Read(ref this.active) != 0;

        public RuntimeProfilingAmbientSegment Segment => Volatile.Read(ref this.segment);

        public void Activate(RuntimeProfilingAmbientSegment value)
        {
            ArgumentNullException.ThrowIfNull(value);
            Volatile.Write(ref this.segment, value);
        }

        public void Deactivate()
        {
            Interlocked.Exchange(ref this.active, 0);
        }
    }
}

/// <summary>Identifies the measured segment currently associated with application execution.</summary>
/// <example><code>var sessionKey = segment.SessionKey;</code></example>
public sealed class RuntimeProfilingAmbientSegment
{
    internal RuntimeProfilingAmbientSegment(
        Guid segmentId,
        Guid sessionId,
        Guid runId,
        string sessionKey,
        string runKey
    )
    {
        this.SegmentId = segmentId;
        this.SessionId = sessionId;
        this.RunId = runId;
        this.SessionKey = sessionKey;
        this.RunKey = runKey;
    }

    internal Guid SegmentId { get; }

    internal Guid SessionId { get; }

    internal Guid RunId { get; }

    /// <summary>Gets the public session key.</summary>
    /// <example><code>var sessionKey = segment.SessionKey;</code></example>
    public string SessionKey { get; }

    /// <summary>Gets the complete public process-run key.</summary>
    /// <example><code>var runKey = segment.RunKey;</code></example>
    public string RunKey { get; }
}
